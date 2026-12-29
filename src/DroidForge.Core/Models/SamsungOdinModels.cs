namespace DroidForge.Core.Models;

/// <summary>Transport backend used for Samsung Download Mode communication.</summary>
public enum SamsungOdinTransportMode
{
    Auto = 0,
    HeimdallCli,
    NativeLokeUsb,
}

/// <summary>Standard Samsung Odin firmware tarball slots.</summary>
public enum SamsungOdinSlot
{
    Unknown = 0,
    BL,
    AP,
    CP,
    CSC,
    HomeCsc,
    Userdata,
    Pit,
}

/// <summary>A single firmware image/archive entry extracted or indexed from a Samsung `.tar` / `.tar.md5` container.</summary>
public sealed record SamsungOdinPartitionEntry(
    string EntryName,
    string PartitionName,
    long SizeBytes,
    bool IsLz4Compressed,
    bool IsAllowlistedForHeimdall);

/// <summary>Inspected Samsung Odin package loaded into one slot (`BL`, `AP`, `CP`, `CSC`, `HOME_CSC`, `USERDATA`, `PIT`).</summary>
public sealed record SamsungOdinSlotPackage(
    SamsungOdinSlot Slot,
    string FilePath,
    long FileSizeBytes,
    bool HasEmbeddedMd5,
    bool? Md5Verified,
    string? ExpectedMd5,
    string? ComputedMd5,
    bool WipesUserDataByDefault,
    IReadOnlyList<SamsungOdinPartitionEntry> Entries,
    IReadOnlyList<string> Notes,
    bool HasUnsafeEntries = false,
    int? SwRevBinary = null,
    IReadOnlyList<SamsungPitPartitionEntry>? PitEntries = null);

/// <summary>A single partition definition parsed from <c>heimdall print-pit</c>.</summary>
public sealed record SamsungPitPartitionEntry(
    string PartitionName,
    int? Identifier,
    string? FlashFileName,
    long? BlockSizeOrCount);

/// <summary>Read-only Samsung device diagnostics queried over ADB system properties (`CSC`, `Knox`, `BL`, `CP`, `PDA`).</summary>
public sealed record SamsungDeviceDiagnostics(
    string DeviceSerial,
    string? Model,
    string? ProductName,
    string? SalesCodeCsc,
    string? BootloaderVersion,
    string? BasebandVersion,
    string? PdaBuildVersion,
    int? KnoxWarrantyBit,
    string? CarrierId,
    bool SupportsDownloadModeReboot,
    DateTimeOffset CapturedAt)
{
    public string KnoxSummary => KnoxWarrantyBit switch
    {
        0 => "0x0 (Intact)",
        1 => "0x1 (Tripped)",
        null => "Unavailable",
        _ => $"0x{KnoxWarrantyBit:X}",
    };
}

/// <summary>Download-mode USB / Heimdall readiness snapshot for Samsung flashing.</summary>
public sealed record SamsungDownloadDeviceInfo(
    bool IsDownloadDeviceDetected,
    string DetectionMethod,
    string? UsbVidPid,
    string? Description,
    bool HeimdallAvailable,
    string? HeimdallVersion,
    string? HeimdallPath,
    DateTimeOffset CheckedAt);

/// <summary>Combined pre-flash validation summary across all loaded Odin slots, device properties, and Heimdall.</summary>
public sealed record SamsungOdinValidationReport(
    bool CanFlash,
    bool IncludesUserDataWipeCsc,
    int LoadedSlotCount,
    int PassCount,
    int WarningCount,
    int BlockCount,
    IReadOnlyList<FirmwareCompatibilityCheck> Checks,
    DateTimeOffset EvaluatedAt,
    int? DeviceSwRevBinary = null,
    int? PackageMinSwRevBinary = null,
    int? PitEntryCount = null,
    SamsungOdinTransportMode TransportMode = SamsungOdinTransportMode.Auto);

/// <summary>Granular byte/chunk progress reported during Samsung Download Mode flashing.</summary>
public sealed record SamsungFlashProgress(
    long BytesSent,
    long TotalBytes,
    string PartitionName,
    double Percent,
    string Detail);
