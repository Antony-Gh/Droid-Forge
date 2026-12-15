using System.Diagnostics;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Infrastructure.Adb;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Processes;

/// <summary>
/// Launches external, user-installed <c>scrcpy</c> sessions using strict <see cref="ProcessStartInfo.ArgumentList"/>
/// construction (never shell execution), propagates the configured <c>ADB</c> binary environment variable,
/// and registers live windows with <see cref="ChildProcessRegistry"/> for clean shutdown cleanup.
/// </summary>
public sealed class ScrcpyProcessLauncher(
    IToolRegistry toolRegistry,
    IChildProcessRegistry childProcessRegistry,
    ILogger<ScrcpyProcessLauncher> logger,
    TimeProvider? timeProvider = null) : IScrcpyLauncher
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ChildProcessRegistry? _registry = childProcessRegistry as ChildProcessRegistry;

    public Result<IReadOnlyList<string>> BuildArguments(
        DeviceSerial serial,
        string? windowTitle,
        ScrcpyLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string> { "--serial", serial.Value };

        if (options.MaxSize is { } maxSize and > 0)
        {
            args.Add("--max-size");
            args.Add(Math.Clamp(maxSize, 320, 4096).ToString());
        }

        if (options.MaxFps is { } maxFps and > 0)
        {
            args.Add("--max-fps");
            args.Add(Math.Clamp(maxFps, 1, 240).ToString());
        }

        if (options.BitRateMbps is { } bitrate and > 0)
        {
            args.Add("--video-bit-rate");
            args.Add($"{Math.Clamp(bitrate, 1, 100)}M");
        }

        if (options.StayAwake)
        {
            args.Add("--stay-awake");
        }

        if (options.TurnScreenOff)
        {
            args.Add("--turn-screen-off");
        }

        if (options.ReadOnly)
        {
            args.Add("--no-control");
        }

        if (options.AlwaysOnTop)
        {
            args.Add("--always-on-top");
        }

        if (options.DisableAudio)
        {
            args.Add("--no-audio");
        }

        if (options.UseVirtualDisplay)
        {
            if (!ScrcpyCompatibility.IsValidVirtualDisplaySpec(options.VirtualDisplaySpec))
            {
                return Result<IReadOnlyList<string>>.Failure(
                    ErrorCode.ValidationFailed,
                    "Virtual display geometry must match WIDTHxHEIGHT or WIDTHxHEIGHT/DPI (e.g. 1920x1080 or 1280x720/240), or be left blank.");
            }

            args.Add(string.IsNullOrWhiteSpace(options.VirtualDisplaySpec)
                ? "--new-display"
                : $"--new-display={options.VirtualDisplaySpec.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            var sanitizedTitle = windowTitle.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (sanitizedTitle.Length > 0)
            {
                args.Add($"--window-title={sanitizedTitle}");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.RecordFilePath))
        {
            var recordPath = options.RecordFilePath.Trim();
            if (!Path.IsPathFullyQualified(recordPath)
                || recordPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                || (!recordPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                    && !recordPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)))
            {
                return Result<IReadOnlyList<string>>.Failure(
                    ErrorCode.ValidationFailed,
                    "Screen recording output must be an absolute .mp4 or .mkv file path.");
            }

            args.Add($"--record={recordPath}");
        }

        return Result<IReadOnlyList<string>>.Success(args);
    }

    public async Task<Result<ScrcpySessionInfo>> LaunchAsync(
        DeviceSerial serial,
        string? windowTitle,
        ScrcpyLaunchOptions options,
        Action<int>? onExited = null,
        CancellationToken cancellationToken = default)
    {
        var scrcpy = toolRegistry.Get(ToolKind.Scrcpy);
        if (scrcpy.Status == ToolStatus.NotChecked)
        {
            await toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
            scrcpy = toolRegistry.Get(ToolKind.Scrcpy);
        }

        if (!scrcpy.IsAvailable || string.IsNullOrWhiteSpace(scrcpy.Path))
        {
            return Result<ScrcpySessionInfo>.Failure(
                scrcpy.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid ? ErrorCode.ToolInvalid : ErrorCode.ToolNotFound,
                scrcpy.Message ?? "External scrcpy executable was not found. Install scrcpy or set its path in Settings.");
        }

        if (options.DisableAudio && !ScrcpyCompatibility.SupportsNoAudio(scrcpy.Version))
        {
            return Result<ScrcpySessionInfo>.Failure(
                ErrorCode.ValidationFailed,
                $"Audio control (--no-audio) requires external scrcpy 2.0 or newer (detected version: {scrcpy.Version}).");
        }

        if (options.UseVirtualDisplay && !ScrcpyCompatibility.SupportsVirtualDisplay(scrcpy.Version))
        {
            return Result<ScrcpySessionInfo>.Failure(
                ErrorCode.ValidationFailed,
                $"Virtual display mode (--new-display) requires external scrcpy 3.0 or newer (detected version: {scrcpy.Version}).");
        }

        var argsRes = BuildArguments(serial, windowTitle, options);
        if (!argsRes.IsSuccess)
        {
            return Result<ScrcpySessionInfo>.Failure(argsRes.Error);
        }

        if (!string.IsNullOrWhiteSpace(options.RecordFilePath))
        {
            var dir = Path.GetDirectoryName(options.RecordFilePath.Trim());
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = scrcpy.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var arg in argsRes.Value)
        {
            psi.ArgumentList.Add(arg);
        }

        var adb = toolRegistry.Get(ToolKind.Adb);
        if (adb.IsAvailable && !string.IsNullOrWhiteSpace(adb.Path))
        {
            psi.Environment["ADB"] = adb.Path;
        }

        var optionalEnv = AdbEnvironmentHelper.BuildOptionalEnvironment();
        if (optionalEnv is not null)
        {
            foreach (var kv in optionalEnv)
            {
                psi.Environment[kv.Key] = kv.Value;
            }
        }

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true,
        };

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return Result<ScrcpySessionInfo>.Failure(ErrorCode.ToolStartFailed, "Could not start scrcpy process.");
            }
        }
        catch (Exception ex)
        {
            process.Dispose();
            return Result<ScrcpySessionInfo>.Failure(ErrorCode.ToolStartFailed, $"Failed to start scrcpy: {ex.Message}");
        }

        var pid = process.Id;
        var trackingHandle = _registry?.Track(
            process,
            Path.GetFileName(scrcpy.Path),
            !string.IsNullOrWhiteSpace(options.RecordFilePath) ? $"scrcpy mirror+record ({serial.Value})" : $"scrcpy mirror ({serial.Value})",
            killEntireProcessTree: true);

        // Drain stdout/stderr asynchronously so scrcpy buffers never block the child process.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(
                    process.StandardOutput.ReadToEndAsync(),
                    process.StandardError.ReadToEndAsync()).ConfigureAwait(false);
            }
            catch
            {
            }
        }, CancellationToken.None);

        process.Exited += (_, _) =>
        {
            trackingHandle?.Dispose();
            onExited?.Invoke(pid);
            process.Dispose();
        };

        logger.LogInformation("Started external scrcpy session PID={Pid} for device {Serial} (Recording={Recording}).",
            pid,
            serial.Value,
            !string.IsNullOrWhiteSpace(options.RecordFilePath));

        return Result<ScrcpySessionInfo>.Success(new ScrcpySessionInfo(
            ProcessId: pid,
            Serial: serial.Value,
            ExecutablePath: scrcpy.Path,
            IsRecording: !string.IsNullOrWhiteSpace(options.RecordFilePath),
            RecordFilePath: string.IsNullOrWhiteSpace(options.RecordFilePath) ? null : options.RecordFilePath.Trim(),
            StartedAt: _timeProvider.GetUtcNow()));
    }

    public bool StopSession(int processId) => childProcessRegistry.TryTerminate(processId, killEntireTreeOverride: true);
}
