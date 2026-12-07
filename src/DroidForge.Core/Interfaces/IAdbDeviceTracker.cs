using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Event-driven stream listener for ADB daemon device changes via <c>host:track-devices-l</c>,
/// removing reliance on aggressive polling when the local ADB daemon is running.
/// </summary>
public interface IAdbDeviceTracker : IDisposable, IAsyncDisposable
{
    bool IsTrackingActive { get; }

    string MechanismDescription { get; }

    event EventHandler<IReadOnlyList<DeviceListEntry>>? DevicesChanged;

    event EventHandler<bool>? TrackingStateChanged;

    void Start();

    Task StopAsync();
}
