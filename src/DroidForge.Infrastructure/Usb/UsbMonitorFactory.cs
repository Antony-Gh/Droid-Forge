using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Usb;

/// <summary>No-op fallback USB monitor for unsupported host platforms without a registered native hot-plug monitor (Windows, Linux, and macOS IOKit monitors are registered in <see cref="UsbMonitorFactory"/>).</summary>
public sealed class PollingFallbackUsbMonitor(string reason = "Periodic Polling") : IUsbMonitor
{
    public bool IsNativeMonitoringActive => false;

    public string MechanismDescription { get; } = reason;

    public event EventHandler<UsbChangeEvent>? UsbChanged
    {
        add { }
        remove { }
    }

    public void Start() { }

    public Task StopAsync() => Task.CompletedTask;

    public void Dispose() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public static class UsbMonitorFactory
{
    public static IUsbMonitor CreateForCurrentPlatform(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);

        if (OperatingSystem.IsWindows())
        {
            return new WindowsUsbMonitor(loggerFactory.CreateLogger<WindowsUsbMonitor>());
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxUsbMonitor(loggerFactory.CreateLogger<LinuxUsbMonitor>());
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacOsIokitUsbMonitor(loggerFactory.CreateLogger<MacOsIokitUsbMonitor>());
        }

        return new PollingFallbackUsbMonitor();
    }
}
