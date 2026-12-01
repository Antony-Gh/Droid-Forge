namespace DroidForge.Core.Models;

/// <summary>Negotiated ADB Sync capabilities advertised by the connected ADB server and target device.</summary>
public sealed record AdbSyncCapabilities(
    bool SupportsStatV2,
    bool SupportsListV2,
    bool SupportsSendRecvV2,
    IReadOnlySet<string> RawFeatures)
{
    public static AdbSyncCapabilities V1Only { get; } = new(
        SupportsStatV2: false,
        SupportsListV2: false,
        SupportsSendRecvV2: false,
        RawFeatures: new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>Byte-level transfer progress reported during ADB Sync <c>SEND</c> and <c>RECV</c> operations.</summary>
public sealed record TransferProgress(
    long BytesTransferred,
    long? TotalBytes,
    double? Percentage,
    double? BytesPerSecond,
    string? CurrentItemName = null);
