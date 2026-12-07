using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>
/// Launches an external, user-installed <c>scrcpy</c> process with explicit <c>ArgumentList</c>
/// binding and lifecycle tracking in <see cref="IChildProcessRegistry"/>.
/// Never bundles third-party binaries or FFmpeg libraries.
/// </summary>
public interface IScrcpyLauncher
{
    Result<IReadOnlyList<string>> BuildArguments(
        DeviceSerial serial,
        string? windowTitle,
        ScrcpyLaunchOptions options);

    Task<Result<ScrcpySessionInfo>> LaunchAsync(
        DeviceSerial serial,
        string? windowTitle,
        ScrcpyLaunchOptions options,
        Action<int>? onExited = null,
        CancellationToken cancellationToken = default);

    bool StopSession(int processId);
}
