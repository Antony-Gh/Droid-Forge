using System.Collections.Concurrent;
using DroidForge.Application.Operations;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Application.Services;

public interface IScrcpyService
{
    event EventHandler? SessionsChanged;

    ScrcpySessionInfo? GetActiveSession(string serial);

    Task<(OperationRecord Record, Result<ScrcpySessionInfo> Outcome)> StartMirroringAsync(
        string serial,
        ScrcpyLaunchOptions? options = null,
        CancellationToken cancellationToken = default);

    bool StopMirroring(string serial);
}

/// <summary>
/// Manages external <c>scrcpy</c> screen mirroring and recording sessions per connected ADB device.
/// Requires an external user-installed <c>scrcpy</c> binary and never bundles third-party executables.
/// </summary>
public sealed class ScrcpyService(
    IScrcpyLauncher scrcpyLauncher,
    IDeviceRegistry deviceRegistry,
    IOperationEngine operationEngine) : IScrcpyService
{
    private readonly ConcurrentDictionary<string, ScrcpySessionInfo> _sessions = new(StringComparer.Ordinal);

    public event EventHandler? SessionsChanged;

    public ScrcpySessionInfo? GetActiveSession(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return null;
        }

        return _sessions.TryGetValue(serial, out var session) ? session : null;
    }

    public Task<(OperationRecord Record, Result<ScrcpySessionInfo> Outcome)> StartMirroringAsync(
        string serial,
        ScrcpyLaunchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = options ?? new ScrcpyLaunchOptions();
        var isRecording = !string.IsNullOrWhiteSpace(effectiveOptions.RecordFilePath);

        var definition = new OperationDefinition<ScrcpySessionInfo>
        {
            Name = isRecording ? "Mirror & Record Screen (scrcpy)" : "Mirror Device Screen (scrcpy)",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.Low,
            DeviceSerial = serial,
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(30),
            ValidateAsync = _ =>
            {
                if (!DeviceSerial.TryCreate(serial, out var parsed))
                {
                    return Task.FromResult(Result.Failure(ErrorCode.ValidationFailed, "Device serial is invalid."));
                }

                var found = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, parsed.Value.Value, StringComparison.Ordinal));
                if (found is null)
                {
                    return Task.FromResult(Result.Failure(ErrorCode.DeviceNotFound, $"Device '{parsed.Value.Value}' is no longer connected."));
                }

                if (found.Engine != DeviceEngine.Adb || found.Status != DeviceStatus.Online || found.Mode != DeviceMode.System)
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.ValidationFailed,
                        $"Screen mirroring requires an online ADB device in System mode (current state: {found.Engine} / {found.Status} / {found.Mode})."));
                }

                if (_sessions.ContainsKey(parsed.Value.Value))
                {
                    return Task.FromResult(Result.Failure(
                        ErrorCode.OperationConflict,
                        $"A scrcpy mirroring session is already active for '{found.DisplayName}'."));
                }

                return Task.FromResult(Result.Success());
            },
            ExecuteAsync = async ctx =>
            {
                var validatedSerial = DeviceSerial.Create(serial);
                var display = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, validatedSerial.Value, StringComparison.Ordinal))?.DisplayName
                    ?? validatedSerial.Value;
                var title = $"DroidForge — {display}";

                ctx.ReportProgress(35, "Launching external scrcpy window...");
                var launchRes = await scrcpyLauncher.LaunchAsync(
                    validatedSerial,
                    title,
                    effectiveOptions,
                    onExited: exitedPid =>
                    {
                        if (_sessions.TryGetValue(validatedSerial.Value, out var existing) && existing.ProcessId == exitedPid)
                        {
                            _sessions.TryRemove(validatedSerial.Value, out _);
                            SessionsChanged?.Invoke(this, EventArgs.Empty);
                        }
                    },
                    cancellationToken: ctx.CancellationToken).ConfigureAwait(false);

                if (!launchRes.IsSuccess)
                {
                    return launchRes;
                }

                _sessions[validatedSerial.Value] = launchRes.Value;
                SessionsChanged?.Invoke(this, EventArgs.Empty);
                ctx.LogInfo($"Started external scrcpy session (PID {launchRes.Value.ProcessId}) for '{display}'.");
                return launchRes;
            },
        };

        return operationEngine.RunAsync(definition, cancellationToken);
    }

    public bool StopMirroring(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || !_sessions.TryRemove(serial, out var session))
        {
            return false;
        }

        var stopped = scrcpyLauncher.StopSession(session.ProcessId);
        SessionsChanged?.Invoke(this, EventArgs.Empty);
        return stopped;
    }
}
