using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Usb;

/// <summary>Honest no-op USB monitor for platforms where native hot-plug bindings are not yet active (macOS IOKit planned).</summary>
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
