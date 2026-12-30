using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

namespace DroidForge.Core.Interfaces;

/// <summary>Capabilities reported by the verified first-party Android Companion service over DFCP v1.</summary>
public sealed record CompanionCapabilities(
    int SdkInt,
    string VersionName,
    long VersionCode,
    bool ContactsGranted,
    bool CallLogGranted,
    bool SmsGranted,
    bool StorageGranted,
    IReadOnlyList<string> SupportedVideoCodecs,
    IReadOnlyList<string> SupportedAudioCodecs);

/// <summary>Backup collection or storage root exposed by the verified Android Companion service.</summary>
public sealed record CompanionBackupRoot(
    string Id,
    string Label,
    string RootPath,
    long? FreeBytes,
    long? TotalBytes,
    bool RequiresSafConsent);

/// <summary>Live battery, thermal, storage, and power telemetry reported by Android Companion over DFCP v1.</summary>
public sealed record CompanionDeviceTelemetry(
    int BatteryLevelPercent,
    double? BatteryTemperatureCelsius,
    int? BatteryVoltageMillivolts,
    string BatteryStatus,
    string PluggedSource,
    int? ThermalStatusCode,
    string ThermalStatusLabel,
    long StorageAvailableBytes,
    long StorageTotalBytes,
    bool ScreenInteractive,
    bool BatteryOptimizationExempt,
    long TimestampUtcMs);

/// <summary>Clipboard payload returned by Android Companion over DFCP v1.</summary>
public sealed record CompanionClipboardSnapshot(
    string Text,
    bool HasText,
    long CapturedAtUtcMs,
    string? Note = null);

/// <summary>Authenticated DFCP v1 loopback session bound to a single Android device.</summary>
public interface ICompanionSession : IAsyncDisposable
{
    DeviceSerial DeviceSerial { get; }

    int LocalForwardPort { get; }

    Task<Result<long>> PingAsync(CancellationToken cancellationToken = default);

    Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<string>>> GetLogsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<IReadOnlyList<string>>.Success([]));

    Task<Result<CompanionDeviceTelemetry>> GetTelemetryAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CompanionDeviceTelemetry>.Failure(Core.Enums.ErrorCode.ValidationFailed, "Companion telemetry is not supported by this session provider."));

    Task<Result<CompanionClipboardSnapshot>> GetClipboardAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<CompanionClipboardSnapshot>.Failure(Core.Enums.ErrorCode.ValidationFailed, "Companion clipboard read is not supported by this session provider."));

    Task<Result> SetClipboardAsync(string text, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Failure(Core.Enums.ErrorCode.ValidationFailed, "Companion clipboard write is not supported by this session provider."));

    Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default);

    Task<Result<long>> StreamBackupFileAsync(
        string remotePath,
        Stream destination,
        IProgress<long>? bytesProgress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Opens authenticated DFCP v1 sessions over ADB loopback port forwarding.</summary>
public interface ICompanionRpcClient
{
    Task<Result<ICompanionSession>> OpenSessionAsync(
        DeviceSerial serial,
        AndroidPackageName packageName,
        CompanionToken token,
        string? serviceClassName = null,
        CancellationToken cancellationToken = default);
}
