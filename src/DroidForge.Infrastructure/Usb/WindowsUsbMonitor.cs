using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Usb;

/// <summary>
/// Native Windows USB hot-plug monitor using a Win32 message-only window (<c>HWND_MESSAGE</c>) and
/// <c>RegisterDeviceNotificationW</c> for <c>GUID_DEVINTERFACE_USB_DEVICE</c>. Requires zero elevation or external libraries.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUsbMonitor(ILogger<WindowsUsbMonitor> logger, TimeProvider? timeProvider = null) : IUsbMonitor
{
    private const int WmDeviceChange = 0x0219;
    private const int WmQuit = 0x0012;
    private const int DbtDevnodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemovalComplete = 0x8004;
    private const int DbtDevtypDeviceInterface = 0x00000005;
    private const uint DeviceNotifyWindowHandle = 0x00000000;
    private static readonly nint HwndMessage = -3;

    // GUID_DEVINTERFACE_USB_DEVICE {A5DCBF10-6530-11D2-901F-00C04FB951ED}
    private static readonly Guid UsbDeviceInterfaceGuid = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();

    private Thread? _pumpThread;
    private uint _nativeThreadId;
    private volatile bool _active;
    private bool _stopRequested;
    private Task? _shutdownTask;
    private WndProcDelegate? _wndProcKeepAlive;
    private TaskCompletionSource? _stoppedTcs;

    internal TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    public bool IsNativeMonitoringActive => _active;

    public string MechanismDescription => _active
        ? "Win32 WM_DEVICECHANGE (USB Device Interface)"
        : "Periodic Polling (Win32 listener inactive)";

    public event EventHandler<UsbChangeEvent>? UsbChanged;

    public void Start()
    {
        ManualResetEventSlim? startedSignal = null;
        lock (_sync)
        {
            if (_pumpThread is not null)
            {
                if (_stopRequested)
                {
                    logger.LogDebug("Windows USB monitor shutdown is still draining; ignoring overlapping Start().");
                }

                return;
            }

            _stopRequested = false;
            _shutdownTask = null;
            startedSignal = new ManualResetEventSlim(false);
            var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stoppedTcs = stoppedTcs;

            _pumpThread = new Thread(() => RunMessagePump(startedSignal, stoppedTcs))
            {
                IsBackground = true,
                Name = "DroidForge.Win32UsbMonitor",
            };
            _pumpThread.Start();
        }

        startedSignal.Wait(TimeSpan.FromSeconds(3));
        startedSignal.Dispose();
    }

    public Task StopAsync()
    {
        Task shutdownTask;
        lock (_sync)
        {
            if (_pumpThread is null)
            {
                return Task.CompletedTask;
            }

            _stopRequested = true;
            var threadId = _nativeThreadId;
            var workerExitedTask = _stoppedTcs?.Task ?? Task.CompletedTask;
            _shutdownTask ??= StopWorkerAsync(threadId, workerExitedTask);
            shutdownTask = _shutdownTask;
        }

        return shutdownTask;
    }

    private async Task StopWorkerAsync(uint threadId, Task workerExitedTask)
    {
        if (threadId != 0)
        {
            _ = PostThreadMessageW(threadId, WmQuit, 0, 0);
        }

        try
        {
            await workerExitedTask.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Timed out waiting {TimeoutSeconds:F1}s for Windows USB monitor message loop to exit; keeping WndProc delegate pinned until teardown completes.",
                ShutdownTimeout.TotalSeconds);
        }
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void RunMessagePump(ManualResetEventSlim startedSignal, TaskCompletionSource stoppedTcs)
    {
        nint hwnd = 0;
        nint notifyHandle = 0;
        nint hInstance = 0;
        ushort classAtom = 0;
        var className = "DroidForgeUsbMonitor_" + Guid.NewGuid().ToString("N");

        try
        {
            var threadId = GetCurrentThreadId();
            lock (_sync)
            {
                _nativeThreadId = threadId;
                if (_stopRequested)
                {
                    TrySignalStarted(startedSignal);
                    return;
                }
            }

            _wndProcKeepAlive = WindowProc;

            hInstance = GetModuleHandleW(null);
            var wc = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
                hInstance = hInstance,
                lpszClassName = className,
            };

            classAtom = RegisterClassExW(ref wc);
            if (classAtom == 0)
            {
                logger.LogWarning("Win32 RegisterClassExW failed; falling back to periodic polling.");
                TrySignalStarted(startedSignal);
                return;
            }

            hwnd = CreateWindowExW(0, className, "DroidForgeUsbSink", 0, 0, 0, 0, 0, HwndMessage, 0, hInstance, 0);
            if (hwnd == 0)
            {
                logger.LogWarning("Win32 CreateWindowExW (HWND_MESSAGE) failed; falling back to periodic polling.");
                TrySignalStarted(startedSignal);
                return;
            }

            var filter = new DevBroadcastDeviceInterfaceW
            {
                dbcc_size = Marshal.SizeOf<DevBroadcastDeviceInterfaceW>(),
                dbcc_devicetype = DbtDevtypDeviceInterface,
                dbcc_classguid = UsbDeviceInterfaceGuid,
            };

            notifyHandle = RegisterDeviceNotificationW(hwnd, ref filter, DeviceNotifyWindowHandle);

            bool shouldRun;
            lock (_sync)
            {
                shouldRun = !_stopRequested;
                if (shouldRun)
                {
                    _active = notifyHandle != 0;
                }
            }

            logger.LogInformation("Windows USB hot-plug monitor started (Active={Active}).", _active);
            TrySignalStarted(startedSignal);

            if (!shouldRun)
            {
                return;
            }

            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Windows USB monitor message loop terminated unexpectedly.");
            TrySignalStarted(startedSignal);
        }
        finally
        {
            _active = false;
            if (notifyHandle != 0)
            {
                _ = UnregisterDeviceNotification(notifyHandle);
            }

            if (hwnd != 0)
            {
                _ = DestroyWindow(hwnd);
            }

            if (classAtom != 0 && hInstance != 0)
            {
                _ = UnregisterClassW(className, hInstance);
            }

            lock (_sync)
            {
                _wndProcKeepAlive = null;
                _nativeThreadId = 0;
                _pumpThread = null;
                _stopRequested = false;
                _shutdownTask = null;
                _stoppedTcs = null;
            }

            stoppedTcs.TrySetResult();
        }
    }

    private static void TrySignalStarted(ManualResetEventSlim startedSignal)
    {
        try
        {
            startedSignal.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private nint WindowProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmDeviceChange)
        {
            var code = (int)wParam;
            UsbChangeKind? kind = code switch
            {
                DbtDeviceArrival => UsbChangeKind.DeviceArrived,
                DbtDeviceRemovalComplete => UsbChangeKind.DeviceRemoved,
                DbtDevnodesChanged => UsbChangeKind.TopologyChanged,
                _ => null,
            };

            if (kind is not null)
            {
                UsbChanged?.Invoke(this, new UsbChangeEvent(kind.Value, _timeProvider.GetUtcNow(), $"WM_DEVICECHANGE:0x{code:X4}"));
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevBroadcastDeviceInterfaceW
    {
        public int dbcc_size;
        public int dbcc_devicetype;
        public int dbcc_reserved;
        public Guid dbcc_classguid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? dbcc_name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint RegisterDeviceNotificationW(
        nint hRecipient,
        ref DevBroadcastDeviceInterfaceW notificationFilter,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(nint handle);
}
