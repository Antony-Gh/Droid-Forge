using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Infrastructure.Security;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging;

namespace DroidForge.Infrastructure.Adb;

/// <summary>Discovers and validates ADB and Fastboot executables across configured, bundled, SDK, and system locations.</summary>
public sealed class ToolLocator(
    IPlatformService platformService,
    IProcessRunner processRunner,
    ILogger<ToolLocator> logger,
    TimeProvider? timeProvider = null) : IToolLocator
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<ToolInfo> LocateAsync(
        ToolKind kind,
        string? configuredPath,
        CancellationToken cancellationToken = default)
    {
        var checkedAt = _timeProvider.GetUtcNow();
        var baseName = kind switch
        {
            ToolKind.Adb => "adb",
            ToolKind.Fastboot => "fastboot",
            ToolKind.Scrcpy => "scrcpy",
            ToolKind.Heimdall => "heimdall",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported tool kind."),
        };
        var executableFileName = platformService.GetExecutableFileName(baseName);

        // 1. User-configured path takes exclusive precedence when set.
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var resolved = ResolveConfiguredExecutable(configuredPath.Trim(), executableFileName);
            if (resolved is null || !File.Exists(resolved))
            {
                return new ToolInfo
                {
                    Kind = kind,
                    Status = ToolStatus.ConfiguredPathInvalid,
                    Path = configuredPath.Trim(),
                    Source = ToolSource.UserConfigured,
                    Message = $"Configured {baseName} path was not found.",
                    TechnicalDetails = LogSanitizer.Sanitize($"Path does not exist: {configuredPath.Trim()}"),
                    SearchedLocations = [configuredPath.Trim()],
                    CheckedAt = checkedAt,
                };
            }

            var probe = await ProbeExecutableAsync(kind, resolved, ToolSource.UserConfigured, [resolved], checkedAt, cancellationToken)
                .ConfigureAwait(false);
            return probe.Status == ToolStatus.Invalid
                ? probe with { Status = ToolStatus.ConfiguredPathInvalid }
                : probe;
        }

        // 2. Search platform locations in priority order.
        var searchLocations = platformService.GetToolSearchLocations(kind);
        var searchedPaths = searchLocations.Select(l => l.Directory).ToArray();
        ToolInfo? firstInvalid = null;

        foreach (var location in searchLocations)
        {
            var candidate = Path.Combine(location.Directory, executableFileName);
            if (!File.Exists(candidate))
            {
                continue;
            }

            var probed = await ProbeExecutableAsync(kind, candidate, location.Source, searchedPaths, checkedAt, cancellationToken)
                .ConfigureAwait(false);
            if (probed.IsAvailable)
            {
                logger.LogInformation(
                    "Detected {ToolKind} {Version} at {SanitizedPath} (Source={Source}).",
                    kind,
                    probed.Version,
                    LogSanitizer.Sanitize(candidate),
                    location.Source);
                return probed;
            }

            firstInvalid ??= probed;
        }

        if (firstInvalid is not null)
        {
            return firstInvalid;
        }

        logger.LogWarning("{ToolKind} executable was not found in {Count} searched locations.", kind, searchedPaths.Length);
        var notFoundMessage = kind switch
        {
            ToolKind.Adb => "ADB was not found. Install Android SDK Platform-Tools or configure its path in Settings.",
            ToolKind.Fastboot => "Fastboot was not found. Install Android SDK Platform-Tools or configure its path in Settings.",
            ToolKind.Scrcpy => "scrcpy was not found (optional external tool). Install scrcpy via your OS package manager or set its executable path in Settings.",
            ToolKind.Heimdall => "Heimdall was not found (optional Samsung Download Mode flasher). Install Heimdall or configure its executable path in Settings.",
            _ => "Executable was not found.",
        };

        return new ToolInfo
        {
            Kind = kind,
            Status = ToolStatus.NotFound,
            Source = ToolSource.Unknown,
            Message = notFoundMessage,
            SearchedLocations = searchedPaths,
            CheckedAt = checkedAt,
        };
    }

    private static string? ResolveConfiguredExecutable(string configuredPath, string executableFileName)
    {
        if (configuredPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(configuredPath))
        {
            return null;
        }

        if (Directory.Exists(configuredPath))
        {
            return Path.Combine(configuredPath, executableFileName);
        }

        return configuredPath;
    }

    private async Task<ToolInfo> ProbeExecutableAsync(
        ToolKind kind,
        string executablePath,
        ToolSource source,
        IReadOnlyList<string> searchedLocations,
        DateTimeOffset checkedAt,
        CancellationToken cancellationToken)
    {
        var args = kind is ToolKind.Adb or ToolKind.Heimdall ? new[] { "version" } : new[] { "--version" };
        var result = await processRunner.RunAsync(
            new ProcessRequest
            {
                FileName = executablePath,
                Arguments = args,
                Timeout = TimeSpan.FromSeconds(10),
                MaxOutputChars = 16 * 1024,
                KillEntireProcessTree = false,
                Environment = AdbEnvironmentHelper.BuildOptionalEnvironment(),
                LogDescription = $"{kind} version probe",
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (result.StartFailed)
        {
            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Invalid,
                Path = executablePath,
                Source = source,
                Message = result.AccessDenied
                    ? $"Permission denied when launching {Path.GetFileName(executablePath)}."
                    : $"Failed to execute {Path.GetFileName(executablePath)}.",
                TechnicalDetails = LogSanitizer.Sanitize(result.StartError),
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }

        if (result.TimedOut)
        {
            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Invalid,
                Path = executablePath,
                Source = source,
                Message = $"{Path.GetFileName(executablePath)} timed out while checking its version.",
                TechnicalDetails = "Version probe exceeded 10s timeout.",
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }

        var combinedOutput = string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardError
            : result.StandardOutput;

        if (result.ExitCode != 0)
        {
            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Invalid,
                Path = executablePath,
                Source = source,
                Message = $"{Path.GetFileName(executablePath)} exited with code {result.ExitCode}.",
                TechnicalDetails = LogSanitizer.Sanitize(string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError),
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }

        if (kind == ToolKind.Adb)
        {
            var parsed = AdbParsers.ParseAdbVersion(combinedOutput);
            if (parsed is null)
            {
                return new ToolInfo
                {
                    Kind = kind,
                    Status = ToolStatus.Invalid,
                    Path = executablePath,
                    Source = source,
                    Message = "Executable did not return a recognizable Android Debug Bridge version banner.",
                    TechnicalDetails = LogSanitizer.Sanitize(combinedOutput),
                    SearchedLocations = searchedLocations,
                    CheckedAt = checkedAt,
                };
            }

            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Available,
                Path = executablePath,
                Source = source,
                Version = parsed.Value.Version,
                ProtocolVersion = parsed.Value.ProtocolVersion,
                Message = $"ADB {parsed.Value.Version} ready.",
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }
        else if (kind == ToolKind.Fastboot)
        {
            var fastbootVer = AdbParsers.ParseFastbootVersion(combinedOutput);
            if (fastbootVer is null)
            {
                return new ToolInfo
                {
                    Kind = kind,
                    Status = ToolStatus.Invalid,
                    Path = executablePath,
                    Source = source,
                    Message = "Executable did not return a recognizable Fastboot version banner.",
                    TechnicalDetails = LogSanitizer.Sanitize(combinedOutput),
                    SearchedLocations = searchedLocations,
                    CheckedAt = checkedAt,
                };
            }

            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Available,
                Path = executablePath,
                Source = source,
                Version = fastbootVer,
                Message = $"Fastboot {fastbootVer} detected.",
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }
        else if (kind == ToolKind.Heimdall)
        {
            var heimdallVer = AdbParsers.ParseHeimdallVersion(combinedOutput);
            if (heimdallVer is null)
            {
                return new ToolInfo
                {
                    Kind = kind,
                    Status = ToolStatus.Invalid,
                    Path = executablePath,
                    Source = source,
                    Message = "Executable did not return a recognizable Heimdall version banner.",
                    TechnicalDetails = LogSanitizer.Sanitize(combinedOutput),
                    SearchedLocations = searchedLocations,
                    CheckedAt = checkedAt,
                };
            }

            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Available,
                Path = executablePath,
                Source = source,
                Version = heimdallVer,
                Message = $"Heimdall {heimdallVer} ready.",
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }
        else
        {
            var scrcpyVer = AdbParsers.ParseScrcpyVersion(combinedOutput);
            if (scrcpyVer is null)
            {
                return new ToolInfo
                {
                    Kind = kind,
                    Status = ToolStatus.Invalid,
                    Path = executablePath,
                    Source = source,
                    Message = "Executable did not return a recognizable scrcpy version banner.",
                    TechnicalDetails = LogSanitizer.Sanitize(combinedOutput),
                    SearchedLocations = searchedLocations,
                    CheckedAt = checkedAt,
                };
            }

            return new ToolInfo
            {
                Kind = kind,
                Status = ToolStatus.Available,
                Path = executablePath,
                Source = source,
                Version = scrcpyVer,
                Message = $"scrcpy {scrcpyVer} ready.",
                SearchedLocations = searchedLocations,
                CheckedAt = checkedAt,
            };
        }
    }
}
