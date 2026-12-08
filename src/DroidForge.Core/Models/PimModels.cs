namespace DroidForge.Core.Models;

public enum PimDataKind
{
    Contacts = 0,
    SmsMessages = 1,
    CallLogs = 2,
}

public sealed record PimContactEntry(
    string? DisplayName,
    string? PhoneNumber,
    string? AccountName = null);

public sealed record PimSmsEntry(
    string? Address,
    long? DateUnixMs,
    string? MessageType,
    string? Body);

public sealed record PimCallLogEntry(
    string? Number,
    string? CachedName,
    long? DateUnixMs,
    long? DurationSeconds,
    string? CallType);

public sealed record PimExportBundle(
    string DeviceSerial,
    DateTimeOffset ExportedAt,
    IReadOnlyList<PimContactEntry> Contacts,
    IReadOnlyList<PimSmsEntry> SmsMessages,
    IReadOnlyList<PimCallLogEntry> CallLogs);

public sealed record PimExportSummary(
    string JsonPath,
    int ContactCount,
    int SmsCount,
    int CallLogCount,
    string Sha256Hex,
    IReadOnlyList<string>? CsvPaths = null);
