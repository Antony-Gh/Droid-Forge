using System.Collections.Concurrent;
using System.Diagnostics;
using DroidForge.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Processes;

/// <summary>
/// Thread-safe registry of live child processes spawned by DroidForge.
/// Ensures running child processes can be observed, cancelled, and reliably terminated on shutdown.
/// </summary>
public sealed class ChildProcessRegistry(
    ILogger<ChildProcessRegistry> logger,
    TimeProvider? timeProvider = null) : IChildProcessRegistry
{
    private static readonly TimeSpan DefaultGracefulTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<int, TrackedEntry> _active = new();

    public int ActiveCount => _active.Count;

    public IReadOnlyList<TrackedChildProcessInfo> GetActiveProcesses() =>
        _active.Values.Select(e => e.Info).ToArray();

    /// <summary>
    /// Registers a started <see cref="Process"/> and returns an idempotent <see cref="IDisposable"/> handle
    /// that removes the entry when execution finishes.
    /// </summary>
    public IDisposable Track(Process process, string executableName, string description, bool killEntireProcessTree)
    {
        ArgumentNullException.ThrowIfNull(process);

        int pid;
        try
        {
            pid = process.Id;
        }
        catch (InvalidOperationException)
        {
            return NoOpRegistration.Instance;
        }

        var info = new TrackedChildProcessInfo(
            pid,
            executableName,
            description,
            killEntireProcessTree,
            _timeProvider.GetUtcNow());

        var entry = new TrackedEntry(process, info);
        _active[pid] = entry;
        return new TrackingHandle(this, pid, entry);
    }

    public bool TryTerminate(int processId, bool? killEntireTreeOverride = null)
    {
        if (!_active.TryGetValue(processId, out var entry))
        {
            return false;
        }

        return TryKillEntry(entry, killEntireTreeOverride ?? entry.Info.KillEntireProcessTree);
    }

    public async Task<int> TerminateAllAsync(TimeSpan? gracefulTimeout = null, CancellationToken cancellationToken = default)
    {
        var snapshot = _active.Values.ToArray();
        if (snapshot.Length == 0)
        {
            return 0;
        }

        var signaled = 0;
        var waitTasks = new List<Task>(snapshot.Length);
        var timeout = gracefulTimeout is { } t && t > TimeSpan.Zero ? t : DefaultGracefulTimeout;

        foreach (var entry in snapshot)
        {
            if (TryKillEntry(entry, entry.Info.KillEntireProcessTree))
            {
                signaled++;
                waitTasks.Add(WaitQuietlyAsync(entry.Process, timeout, cancellationToken));
            }
        }

        if (waitTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(waitTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Best-effort wait during shutdown.
            }
        }

        foreach (var entry in snapshot)
        {
            _active.TryRemove(new KeyValuePair<int, TrackedEntry>(entry.Info.ProcessId, entry));
        }

        if (signaled > 0)
        {
            logger.LogInformation("ChildProcessRegistry terminated {Count} active child process(es).", signaled);
        }

        return signaled;
    }

    public void Dispose() => TerminateAllAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await TerminateAllAsync().ConfigureAwait(false);

    private bool TryKillEntry(TrackedEntry entry, bool entireTree)
    {
        try
        {
            if (entry.Process.HasExited)
            {
                return false;
            }

            entry.Process.Kill(entireTree);
            return true;
        }
        catch (InvalidOperationException)
        {
            // Already exited or disposed (ObjectDisposedException derives from InvalidOperationException).
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to terminate tracked process {ProcessId} ({Executable}).",
                entry.Info.ProcessId,
                entry.Info.ExecutableName);
            return false;
        }
    }

    private static async Task WaitQuietlyAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Process already exited, disposed, or timed out waiting for OS reap.
        }
    }

    private void Untrack(int processId, TrackedEntry entry) =>
        _active.TryRemove(new KeyValuePair<int, TrackedEntry>(processId, entry));

    private sealed record TrackedEntry(Process Process, TrackedChildProcessInfo Info);

    private sealed class NoOpRegistration : IDisposable
    {
        public static NoOpRegistration Instance { get; } = new();
        public void Dispose() { }
    }

    private sealed class TrackingHandle(ChildProcessRegistry owner, int processId, TrackedEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Untrack(processId, entry);
            }
        }
    }
}
