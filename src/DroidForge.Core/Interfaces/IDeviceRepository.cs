using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Persistent record of devices seen by this installation.</summary>
public interface IDeviceRepository
{
    Task UpsertAsync(KnownDevice device, CancellationToken cancellationToken = default);

    Task<KnownDevice?> GetAsync(string serial, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KnownDevice>> GetAllAsync(CancellationToken cancellationToken = default);

    Task RecordSessionStartAsync(DeviceSession session, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task UpdateSessionStateAsync(DeviceSession session, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task RecordSessionEndAsync(Guid sessionId, DateTimeOffset disconnectedAt, DeviceStatus lastStatus, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task<IReadOnlyList<DeviceSession>> GetRecentSessionsAsync(int limit = 50, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DeviceSession>>([]);
}
