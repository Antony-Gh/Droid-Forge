using DroidForge.Core.Enums;

namespace DroidForge.Core.Models;

public sealed record OtaPackageValidation(
    string PackagePath,
    long SizeBytes,
    string Sha256,
    bool IsValidOtaZip,
    bool HasPayloadBin,
    bool HasUpdaterScript,
    string? TargetDevice,
    string? PostBuild,
    string? SecurityPatch,
    IReadOnlyList<string> Notes);

public sealed record RecoveryEntryGuide(
    string Manufacturer,
    string KeyCombination,
    string AdbCommand,
    string Notes);

public sealed record RecoveryLogResult(
    string DeviceSerial,
    string SourcePath,
    DateTimeOffset CapturedAt,
    string Content);

public sealed record OemUnlockGuide(
    string Manufacturer,
    bool SupportsStandardFastbootUnlock,
    string OfficialPortal,
    string Prerequisites,
    string Warnings);

public sealed record BootloaderUnlockStatus(
    string DeviceSerial,
    string Product,
    BootloaderLockState LockState,
    bool? SecureBoot,
    bool? UnlockAllowedByOem,
    bool IsInBootloaderMode,
    string Summary,
    IReadOnlyList<string> Prerequisites);
