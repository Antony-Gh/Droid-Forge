using DroidForge.Core.Entities;

namespace DroidForge.Core.Interfaces;

/// <summary>Persistent record of devices seen by this installation.</summary>
public interface IDeviceRepository
{
    Task UpsertAsync(KnownDevice device, CancellationToken cancellationToken = default);

    Task<KnownDevice?> GetAsync(string serial, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KnownDevice>> GetAllAsync(CancellationToken cancellationToken = default);
}
