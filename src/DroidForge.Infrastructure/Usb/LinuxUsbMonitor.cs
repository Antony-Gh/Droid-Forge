using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Usb;

/// <summary>
/// Native Linux USB hot-plug monitor supporting kernel <c>AF_NETLINK</c> (<c>NETLINK_KOBJECT_UEVENT</c>) events
/// with automatic fallback to <c>/dev/bus/usb</c> <c>inotify</c> (<see cref="FileSystemWatcher"/>), and honest
/// polling fallback when neither kernel interface is accessible (e.g., restricted containers).
/// </summary>
public sealed class LinuxUsbMonitor(
    ILogger<LinuxUsbMonitor> logger,
    string usbBusPath = "/dev/bus/usb",
    TimeProvider? timeProvider = null,
    bool enableNetlink = true) : IUsbMonitor
{
    private const int AfNetlink = 16;
    private const int SockDgram = 2;
    private const int SockCloexec = 0x80000;
    private const int NetlinkKobjectUevent = 15;
    private const uint UeventKernelGroupMask = 1;
    private const short PollIn = 0x0001;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();

    private FileSystemWatcher? _watcher;
    private Thread? _netlinkThread;
    private CancellationTokenSource? _netlinkCts;
    private volatile bool _netlinkActive;

    public bool IsNativeMonitoringActive { get; private set; }

    public string MechanismDescription => IsNativeMonitoringActive
        ? (_netlinkActive ? "Linux AF_NETLINK (udev kobject uevent)" : $"Linux inotify ({usbBusPath})")
        : "Periodic Polling (netlink & /dev/bus/usb unavailable)";

    public event EventHandler<UsbChangeEvent>? UsbChanged;

    public void Start()
    {
        lock (_sync)
        {
            if (_watcher is not null || _netlinkThread is not null)
            {
                return;
            }

            if (enableNetlink
                && OperatingSystem.IsLinux()
                && string.Equals(usbBusPath, "/dev/bus/usb", StringComparison.Ordinal)
                && TryStartNetlinkSocket())
            {
                IsNativeMonitoringActive = true;
                logger.LogInformation("Linux USB hot-plug monitor active via kernel AF_NETLINK (NETLINK_KOBJECT_UEVENT).");
                return;
            }

            if (!Directory.Exists(usbBusPath))
            {
                logger.LogInformation("Linux USB bus directory {Path} not present; using periodic polling.", usbBusPath);
                IsNativeMonitoringActive = false;
                return;
            }

            try
            {
                var watcher = new FileSystemWatcher(usbBusPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    EnableRaisingEvents = true,
                };

                watcher.Created += OnNodeCreated;
                watcher.Deleted += OnNodeDeleted;
                _watcher = watcher;
                _netlinkActive = false;
                IsNativeMonitoringActive = true;
                logger.LogInformation("Linux USB hot-plug monitor watching {Path} via inotify.", usbBusPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not watch {Path}; falling back to periodic polling.", usbBusPath);
                IsNativeMonitoringActive = false;
            }
        }
    }

    public async Task StopAsync()
    {
        FileSystemWatcher? watcher;
        Thread? netlinkThread;
        CancellationTokenSource? netlinkCts;

        lock (_sync)
        {
            watcher = _watcher;
            _watcher = null;
            netlinkThread = _netlinkThread;
            _netlinkThread = null;
            netlinkCts = _netlinkCts;
            _netlinkCts = null;
            _netlinkActive = false;
            IsNativeMonitoringActive = false;
        }

        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnNodeCreated;
            watcher.Deleted -= OnNodeDeleted;
            watcher.Dispose();
        }

        if (netlinkCts is not null)
        {
            await netlinkCts.CancelAsync().ConfigureAwait(false);
            netlinkCts.Dispose();
        }

        if (netlinkThread is not null && netlinkThread.IsAlive)
        {
            netlinkThread.Join(TimeSpan.FromSeconds(1));
        }
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>
    /// Parses a raw Linux kernel <c>kobject_uevent</c> NUL-delimited datagram payload and classifies USB device
    /// arrival/removal events. Exposed as static helper so protocol parsing is verified on all hosts.
    /// </summary>
    public static UsbChangeKind? ParseUeventPayload(ReadOnlySpan<byte> payload, out string? devPath)
    {
        devPath = null;
        if (payload.IsEmpty)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(payload);
        var fields = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        string? action = null;
        string? subsystem = null;
        string? devType = null;

        foreach (var field in fields)
        {
            if (field.StartsWith("ACTION=", StringComparison.Ordinal))
            {
                action = field["ACTION=".Length..];
            }
            else if (field.StartsWith("SUBSYSTEM=", StringComparison.Ordinal))
            {
                subsystem = field["SUBSYSTEM=".Length..];
            }
            else if (field.StartsWith("DEVTYPE=", StringComparison.Ordinal))
            {
                devType = field["DEVTYPE=".Length..];
            }
            else if (field.StartsWith("DEVPATH=", StringComparison.Ordinal))
            {
                devPath = field["DEVPATH=".Length..];
            }
        }

        if (!string.Equals(subsystem, "usb", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (devType is not null
            && !string.Equals(devType, "usb_device", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(devType, "usb_interface", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return action?.ToLowerInvariant() switch
        {
            "add" => UsbChangeKind.DeviceArrived,
            "remove" => UsbChangeKind.DeviceRemoved,
            "bind" or "unbind" or "change" => UsbChangeKind.TopologyChanged,
            _ => null,
        };
    }

    [SupportedOSPlatform("linux")]
    private bool TryStartNetlinkSocket()
    {
        var fd = NetlinkSocket(AfNetlink, SockDgram | SockCloexec, NetlinkKobjectUevent);
        if (fd < 0)
        {
            logger.LogDebug("AF_NETLINK socket unavailable (errno={Errno}); trying inotify fallback.", Marshal.GetLastPInvokeError());
            return false;
        }

        var addr = new SockAddrNl
        {
            Family = (ushort)AfNetlink,
            Pad = 0,
            Pid = 0,
            Groups = UeventKernelGroupMask,
        };

        if (NetlinkBind(fd, ref addr, Marshal.SizeOf<SockAddrNl>()) != 0)
        {
            logger.LogDebug("AF_NETLINK bind failed (errno={Errno}); trying inotify fallback.", Marshal.GetLastPInvokeError());
            _ = NetlinkClose(fd);
            return false;
        }

        var cts = new CancellationTokenSource();
        _netlinkCts = cts;
        _netlinkActive = true;
        _netlinkThread = new Thread(() => RunNetlinkLoop(fd, cts.Token))
        {
            IsBackground = true,
            Name = "DroidForge.LinuxNetlinkUsbMonitor",
        };
        _netlinkThread.Start();
        return true;
    }

    [SupportedOSPlatform("linux")]
    private void RunNetlinkLoop(int fd, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var pfd = new PollFd { Fd = fd, Events = PollIn, Revents = 0 };
                var pollResult = NetlinkPoll(ref pfd, 1, 250);
                if (pollResult <= 0)
                {
                    continue;
                }

                if ((pfd.Revents & PollIn) == 0)
                {
                    continue;
                }

                var received = NetlinkRecv(fd, buffer, (nuint)buffer.Length, 0);
                if (received <= 0)
                {
                    continue;
                }

                var kind = ParseUeventPayload(buffer.AsSpan(0, (int)received), out var devPath);
                if (kind is { } usbKind)
                {
                    UsbChanged?.Invoke(this, new UsbChangeEvent(usbKind, _timeProvider.GetUtcNow(), devPath));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Linux AF_NETLINK USB monitor loop exited.");
        }
        finally
        {
            _ = NetlinkClose(fd);
        }
    }

    private void OnNodeCreated(object sender, FileSystemEventArgs e) =>
        UsbChanged?.Invoke(this, new UsbChangeEvent(UsbChangeKind.DeviceArrived, _timeProvider.GetUtcNow(), e.FullPath));

    private void OnNodeDeleted(object sender, FileSystemEventArgs e) =>
        UsbChanged?.Invoke(this, new UsbChangeEvent(UsbChangeKind.DeviceRemoved, _timeProvider.GetUtcNow(), e.FullPath));

    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddrNl
    {
        public ushort Family;
        public ushort Pad;
        public uint Pid;
        public uint Groups;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", EntryPoint = "socket", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern int NetlinkSocket(int domain, int type, int protocol);

    [DllImport("libc", EntryPoint = "bind", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern int NetlinkBind(int sockfd, ref SockAddrNl addr, int addrlen);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern int NetlinkPoll(ref PollFd fds, nuint nfds, int timeout);

    [DllImport("libc", EntryPoint = "recv", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern nint NetlinkRecv(int sockfd, byte[] buf, nuint len, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern int NetlinkClose(int fd);
}
