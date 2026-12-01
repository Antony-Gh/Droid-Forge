namespace DroidForge.Core.Interfaces;

/// <summary>Exports local log files to a user-selected destination.</summary>
public interface ILogExportService
{
    /// <summary>Directory containing the application's log files.</summary>
    string LogDirectory { get; }

    /// <summary>Writes a zip archive containing all current log files to <paramref name="destinationFile"/>.</summary>
    /// <returns>Number of log files exported.</returns>
    Task<int> ExportAsync(string destinationFile, CancellationToken cancellationToken = default);
}
