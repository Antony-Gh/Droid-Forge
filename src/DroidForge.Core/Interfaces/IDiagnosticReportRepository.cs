using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>SQLite repository for persisted device health reports (<c>diagnostic_reports</c>).</summary>
public interface IDiagnosticReportRepository
{
    Task<IReadOnlyList<DeviceHealthReport>> GetRecentAsync(int limit = 50, CancellationToken cancellationToken = default);

    Task SaveAsync(DeviceHealthReport report, CancellationToken cancellationToken = default);

    Task DeleteAsync(string reportId, CancellationToken cancellationToken = default);
}
