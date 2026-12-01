namespace DroidForge.Core.Interfaces;

/// <summary>Immutable snapshot describing a currently tracked child process.</summary>
public sealed record TrackedChildProcessInfo(
    int ProcessId,
    string ExecutableName,
    string Description,
    bool KillEntireProcessTree,
    DateTimeOffset StartedAt);

/// <summary>
/// Central registry tracking active child processes spawned by DroidForge so they can be observed,
/// cancelled individually, and terminated reliably during application shutdown to prevent orphan processes.
/// </summary>
public interface IChildProcessRegistry : IDisposable, IAsyncDisposable
{
    /// <summary>Current number of active tracked child processes.</summary>
    int ActiveCount { get; }

    /// <summary>Returns a thread-safe snapshot of all active tracked child processes.</summary>
    IReadOnlyList<TrackedChildProcessInfo> GetActiveProcesses();

    /// <summary>Attempts to terminate a specific tracked process by OS process ID.</summary>
    bool TryTerminate(int processId, bool? killEntireTreeOverride = null);

    /// <summary>
    /// Terminates all currently tracked child processes and waits up to <paramref name="gracefulTimeout"/>
    /// for them to exit cleanly. Returns the number of processes signaled.
    /// </summary>
    Task<int> TerminateAllAsync(TimeSpan? gracefulTimeout = null, CancellationToken cancellationToken = default);
}
