using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Usb;

/// <summary>
/// Native macOS USB hot-plug monitor backed by IOKit matching notifications (<c>IOServiceAddMatchingNotification</c>)
/// hosted on a dedicated background <c>CFRunLoop</c> for <c>IOUSBHostDevice</c> / <c>IOUSBDevice</c>.
/// Falls back cleanly to polling if IOKit/CoreFoundation frameworks fail to initialize.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacOsIokitUsbMonitor(
    ILogger<MacOsIokitUsbMonitor> logger,
    TimeProvider? timeProvider = null) : IUsbMonitor
{
    private const string IoKitLib = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string IoFirstMatchNotification = "IOServiceFirstMatch";
    private const string IoTerminatedNotification = "IOServiceTerminated";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();

    private Thread? _runLoopThread;
    private nint _runLoopRef;
    private volatile bool _active;
    private bool _stopRequested;
    private Task? _shutdownTask;
    private TaskCompletionSource? _stoppedTcs;
    private IoServiceMatchingCallback? _matchedCallbackKeepAlive;
    private IoServiceMatchingCallback? _terminatedCallbackKeepAlive;

    internal TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);

    private delegate void IoServiceMatchingCallback(nint refcon, uint iterator);

    public bool IsNativeMonitoringActive => _active;

    public string MechanismDescription => _active
        ? "macOS IOKit (IOUSBHostDevice Notifications)"
        : "Periodic Polling (macOS IOKit inactive)";

    public event EventHandler<UsbChangeEvent>? UsbChanged;

    public void Start()
    {
        ManualResetEventSlim? started = null;
        lock (_sync)
        {
            if (_runLoopThread is not null)
            {
                if (_stopRequested)
                {
                    logger.LogDebug("macOS IOKit USB monitor shutdown is still draining; ignoring overlapping Start().");
                }

                return;
            }

            _stopRequested = false;
            _shutdownTask = null;
            started = new ManualResetEventSlim(false);
            var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stoppedTcs = stoppedTcs;

            _runLoopThread = new Thread(() => RunIoKitLoop(started, stoppedTcs))
            {
                IsBackground = true,
                Name = "DroidForge.MacOsIoKitUsbMonitor",
            };
            _runLoopThread.Start();
        }

        started.Wait(TimeSpan.FromSeconds(3));
        started.Dispose();
    }

    public Task StopAsync()
    {
        Task shutdownTask;
        lock (_sync)
        {
            if (_runLoopThread is null)
            {
                return Task.CompletedTask;
            }

            _stopRequested = true;
            var runLoop = _runLoopRef;
            var workerExitedTask = _stoppedTcs?.Task ?? Task.CompletedTask;
            _shutdownTask ??= StopWorkerAsync(runLoop, workerExitedTask);
            shutdownTask = _shutdownTask;
        }

        return shutdownTask;
    }

    private async Task StopWorkerAsync(nint runLoop, Task workerExitedTask)
    {
        if (runLoop != 0)
        {
            CFRunLoopStop(runLoop);
        }

        try
        {
            await workerExitedTask.WaitAsync(ShutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Timed out waiting {TimeoutSeconds:F1}s for macOS IOKit USB monitor loop to exit; keeping native callback pins alive until worker teardown completes.",
                ShutdownTimeout.TotalSeconds);
        }
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void RunIoKitLoop(ManualResetEventSlim started, TaskCompletionSource stoppedTcs)
    {
        nint notifyPort = 0;
        nint runLoopSource = 0;
        uint matchedIterator = 0;
        uint terminatedIterator = 0;
        nint kCfRunLoopDefaultMode = 0;

        try
        {
            kCfRunLoopDefaultMode = CFStringCreateWithCString(0, "kCFRunLoopDefaultMode", 0x08000100);
            notifyPort = IONotificationPortCreate(0);
            if (notifyPort == 0 || kCfRunLoopDefaultMode == 0)
            {
                logger.LogWarning("Could not initialize macOS IOKit notification port; falling back to periodic polling.");
                TrySignalStarted(started);
                return;
            }

            var currentRunLoop = CFRunLoopGetCurrent();
            lock (_sync)
            {
                _runLoopRef = currentRunLoop;
                if (_stopRequested)
                {
                    TrySignalStarted(started);
                    return;
                }
            }

            runLoopSource = IONotificationPortGetRunLoopSource(notifyPort);
            CFRunLoopAddSource(currentRunLoop, runLoopSource, kCfRunLoopDefaultMode);

            _matchedCallbackKeepAlive = (_, it) => HandleNotification(it, UsbChangeKind.DeviceArrived);
            _terminatedCallbackKeepAlive = (_, it) => HandleNotification(it, UsbChangeKind.DeviceRemoved);

            var matchArrived = CreateUsbMatchingDict();
            var matchTerminated = CreateUsbMatchingDict();

            if (matchArrived == 0 || matchTerminated == 0)
            {
                logger.LogWarning("Could not create IOKit USB matching dictionary; falling back to periodic polling.");
                TrySignalStarted(started);
                return;
            }

            var kr1 = IOServiceAddMatchingNotification(
                notifyPort,
                IoFirstMatchNotification,
                matchArrived,
                _matchedCallbackKeepAlive,
                0,
                out matchedIterator);

            var kr2 = IOServiceAddMatchingNotification(
                notifyPort,
                IoTerminatedNotification,
                matchTerminated,
                _terminatedCallbackKeepAlive,
                0,
                out terminatedIterator);

            if (kr1 != 0 || kr2 != 0)
            {
                logger.LogWarning("IOServiceAddMatchingNotification failed ({Kr1}/{Kr2}); falling back to periodic polling.", kr1, kr2);
                TrySignalStarted(started);
                return;
            }

            // Drain initial iterators to arm notifications cleanly without flooding startup.
            DrainIterator(matchedIterator);
            DrainIterator(terminatedIterator);

            bool shouldRun;
            lock (_sync)
            {
                shouldRun = !_stopRequested;
                if (shouldRun)
                {
                    _active = true;
                }
            }

            TrySignalStarted(started);
            if (!shouldRun)
            {
                return;
            }

            logger.LogInformation("macOS IOKit USB hot-plug monitor active.");
            CFRunLoopRun();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "macOS IOKit monitor encountered an error; falling back to periodic polling.");
            TrySignalStarted(started);
        }
        finally
        {
            _active = false;
            if (matchedIterator != 0) _ = IOObjectRelease(matchedIterator);
            if (terminatedIterator != 0) _ = IOObjectRelease(terminatedIterator);

            nint runLoopRef;
            lock (_sync)
            {
                runLoopRef = _runLoopRef;
            }

            if (runLoopRef != 0 && runLoopSource != 0 && kCfRunLoopDefaultMode != 0)
            {
                CFRunLoopRemoveSource(runLoopRef, runLoopSource, kCfRunLoopDefaultMode);
            }

            if (notifyPort != 0) IONotificationPortDestroy(notifyPort);
            if (kCfRunLoopDefaultMode != 0) CFRelease(kCfRunLoopDefaultMode);

            lock (_sync)
            {
                _matchedCallbackKeepAlive = null;
                _terminatedCallbackKeepAlive = null;
                _runLoopRef = 0;
                _runLoopThread = null;
                _stopRequested = false;
                _shutdownTask = null;
                _stoppedTcs = null;
            }

            stoppedTcs.TrySetResult();
        }
    }

    private static void TrySignalStarted(ManualResetEventSlim started)
    {
        try
        {
            started.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleNotification(uint iterator, UsbChangeKind kind)
    {
        if (DrainIterator(iterator) > 0)
        {
            UsbChanged?.Invoke(this, new UsbChangeEvent(kind, _timeProvider.GetUtcNow(), "IOKit"));
        }
    }

    private static int DrainIterator(uint iterator)
    {
        var count = 0;
        uint service;
        while ((service = IOIteratorNext(iterator)) != 0)
        {
            count++;
            _ = IOObjectRelease(service);
        }

        return count;
    }

    private static nint CreateUsbMatchingDict()
    {
        var dict = IOServiceMatching("IOUSBHostDevice");
        return dict != 0 ? dict : IOServiceMatching("IOUSBDevice");
    }

    [DllImport(IoKitLib)]
    private static extern nint IONotificationPortCreate(uint mainPort);

    [DllImport(IoKitLib)]
    private static extern void IONotificationPortDestroy(nint notify);

    [DllImport(IoKitLib)]
    private static extern nint IONotificationPortGetRunLoopSource(nint notify);

    [DllImport(IoKitLib, CharSet = CharSet.Ansi)]
    private static extern nint IOServiceMatching(string name);

    [DllImport(IoKitLib, CharSet = CharSet.Ansi)]
    private static extern int IOServiceAddMatchingNotification(
        nint notifyPort,
        string notificationType,
        nint matching,
        IoServiceMatchingCallback callback,
        nint refCon,
        out uint notification);

    [DllImport(IoKitLib)]
    private static extern uint IOIteratorNext(uint iterator);

    [DllImport(IoKitLib)]
    private static extern int IOObjectRelease(uint @object);

    [DllImport(CoreFoundationLib)]
    private static extern nint CFRunLoopGetCurrent();

    [DllImport(CoreFoundationLib)]
    private static extern void CFRunLoopRun();

    [DllImport(CoreFoundationLib)]
    private static extern void CFRunLoopStop(nint rl);

    [DllImport(CoreFoundationLib)]
    private static extern void CFRunLoopAddSource(nint rl, nint source, nint mode);

    [DllImport(CoreFoundationLib)]
    private static extern void CFRunLoopRemoveSource(nint rl, nint source, nint mode);

    [DllImport(CoreFoundationLib, CharSet = CharSet.Ansi)]
    private static extern nint CFStringCreateWithCString(nint alloc, string cStr, uint encoding);

    [DllImport(CoreFoundationLib)]
    private static extern void CFRelease(nint cf);
}
