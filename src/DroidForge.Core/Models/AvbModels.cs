namespace DroidForge.Core.Models;

public enum AvbAlgorithmType : uint
{
    None = 0,
    Sha256Rsa2048 = 1,
    Sha256Rsa4096 = 2,
    Sha256Rsa8192 = 3,
    Sha512Rsa2048 = 4,
    Sha512Rsa4096 = 5,
    Sha512Rsa8192 = 6,
}

public sealed record AvbDescriptorSummary(
    string Kind,
    string Detail);

/// <summary>Read-only Android Verified Boot (<c>AVB0</c> / <c>AVBf</c>) verification metadata report.</summary>
public sealed record AvbInspectionReport(
    string ImagePath,
    string HeaderLocationKind,
    long VbmetaOffset,
    long? OriginalImageSize,
    string RequiredLibavbVersion,
    string AlgorithmName,
    bool IsSigned,
    ulong RollbackIndex,
    uint RollbackIndexLocation,
    uint Flags,
    bool IsHashtreeDisabled,
    bool IsVerificationDisabled,
    string ReleaseString,
    IReadOnlyList<AvbDescriptorSummary> Descriptors,
    IReadOnlyList<string> SecurityWarnings,
    string Summary);
