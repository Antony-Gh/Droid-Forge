using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Usb;

/// <summary>
/// Linux USB hot-plug monitor watching <c>/dev/bus/usb</c> device nodes via kernel <c>inotify</c> (<see cref="FileSystemWatcher"/>).
/// Falls back cleanly to polling if <c>/dev/bus/usb</c> is absent (for example in minimal containers).
/// </summary>
public sealed class LinuxUsbMonitor(
    ILogger<LinuxUsbMonitor> logger,
    string usbBusPath = "/dev/bus/usb",
    TimeProvider? timeProvider = null) : IUsbMonitor
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private FileSystemWatcher? _watcher;

    public bool IsNativeMonitoringActive { get; private set; }

    public string MechanismDescription => IsNativeMonitoringActive
        ? $"Linux inotify ({usbBusPath})"
        : "Periodic Polling (/dev/bus/usb unavailable)";

    public event EventHandler<UsbChangeEvent>? UsbChanged;

    public void Start()
    {
        lock (_sync)
        {
            if (_watcher is not null)
            {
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
                IsNativeMonitoringActive = true;
                logger.LogInformation("Linux USB hot-plug monitor watching {Path}.", usbBusPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not watch {Path}; falling back to periodic polling.", usbBusPath);
                IsNativeMonitoringActive = false;
            }
        }
    }

    public Task StopAsync()
    {
        lock (_sync)
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Created -= OnNodeCreated;
                _watcher.Deleted -= OnNodeDeleted;
                _watcher.Dispose();
                _watcher = null;
            }

            IsNativeMonitoringActive = false;
        }

        return Task.CompletedTask;
    }

    public void Dispose() => _ = StopAsync();

    public ValueTask DisposeAsync() => new(StopAsync());

    private void OnNodeCreated(object sender, FileSystemEventArgs e) =>
        UsbChanged?.Invoke(this, new UsbChangeEvent(UsbChangeKind.DeviceArrived, _timeProvider.GetUtcNow(), e.FullPath));

    private void OnNodeDeleted(object sender, FileSystemEventArgs e) =>
        UsbChanged?.Invoke(this, new UsbChangeEvent(UsbChangeKind.DeviceRemoved, _timeProvider.GetUtcNow(), e.FullPath));
}
