using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>SQLite repository backed by the <c>firmware_packages</c> and <c>firmware_history</c> tables.</summary>
public interface IFirmwareRepository
{
    Task<IReadOnlyList<FirmwarePackageRecord>> GetAllPackagesAsync(CancellationToken cancellationToken = default);

    Task<FirmwarePackageRecord?> GetPackageByIdAsync(string packageId, CancellationToken cancellationToken = default);

    Task UpsertPackageAsync(FirmwarePackageRecord package, CancellationToken cancellationToken = default);

    Task DeletePackageAsync(string packageId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FirmwareHistoryEntry>> GetHistoryAsync(string? packageId = null, int limit = 100, CancellationToken cancellationToken = default);

    Task RecordHistoryAsync(FirmwareHistoryEntry entry, CancellationToken cancellationToken = default);
}
