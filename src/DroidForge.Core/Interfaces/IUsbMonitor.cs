using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Cross-platform USB hot-plug event source used to trigger immediate device re-enumeration without aggressive polling.</summary>
public interface IUsbMonitor : IDisposable, IAsyncDisposable
{
    bool IsNativeMonitoringActive { get; }

    string MechanismDescription { get; }

    event EventHandler<UsbChangeEvent>? UsbChanged;

    void Start();

    Task StopAsync();
}
