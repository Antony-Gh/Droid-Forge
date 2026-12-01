using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Runs external executables safely (argument lists, timeouts, bounded output, cancellation).</summary>
public interface IProcessRunner
{
    /// <summary>
    /// Runs the process to completion. Never throws for process-level failures; they are reported in the result.
    /// </summary>
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default);
}
