using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

public interface IPimSyncService
{
    Task<Result<PimExportSummary>> ExportUsbPimBundleAsync(
        string serial,
        string destinationJsonPath,
        bool includeContacts = true,
        bool includeSms = true,
        bool includeCallLogs = true,
        bool maskSerialInOutput = false,
        CancellationToken cancellationToken = default);

    Task<Result<PimExportSummary>> ExportUsbPimBundleWithCsvAsync(
        string serial,
        string destinationJsonPath,
        bool includeContacts = true,
        bool includeSms = true,
        bool includeCallLogs = true,
        bool maskSerialInOutput = false,
        CancellationToken cancellationToken = default) =>
        ExportUsbPimBundleAsync(serial, destinationJsonPath, includeContacts, includeSms, includeCallLogs, maskSerialInOutput, cancellationToken);
}

/// <summary>
/// Consent-gated, USB-only exporter for Android Contacts, SMS, and Call Logs via
/// strict allowlisted <c>adb shell content query</c> invocations. Never persists PII to SQLite or uploads telemetry.
/// </summary>
public sealed class PimSyncService(
    IAdbClient adbClient,
    IDeviceRegistry deviceRegistry,
    IConfirmationService confirmationService,
    TimeProvider? timeProvider = null,
    ICompanionSessionService? companionSessionService = null,
    ILogger<PimSyncService>? logger = null) : IPimSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task<Result<PimExportSummary>> ExportUsbPimBundleAsync(
        string serial,
        string destinationJsonPath,
        bool includeContacts = true,
        bool includeSms = true,
        bool includeCallLogs = true,
        bool maskSerialInOutput = false,
        CancellationToken cancellationToken = default) =>
        ExportCoreAsync(serial, destinationJsonPath, includeContacts, includeSms, includeCallLogs, maskSerialInOutput, writeCsvCompanions: false, cancellationToken);

    public Task<Result<PimExportSummary>> ExportUsbPimBundleWithCsvAsync(
        string serial,
        string destinationJsonPath,
        bool includeContacts = true,
        bool includeSms = true,
        bool includeCallLogs = true,
        bool maskSerialInOutput = false,
        CancellationToken cancellationToken = default) =>
        ExportCoreAsync(serial, destinationJsonPath, includeContacts, includeSms, includeCallLogs, maskSerialInOutput, writeCsvCompanions: true, cancellationToken);

    public static string FormatContactsCsv(IReadOnlyList<PimContactEntry> contacts)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        var sb = new StringBuilder();
        CsvWriterHelper.AppendCsvRow(sb, "DisplayName", "PhoneNumber", "AccountName");
        foreach (var c in contacts)
        {
            CsvWriterHelper.AppendCsvRow(sb, c.DisplayName, c.PhoneNumber, c.AccountName);
        }

        return sb.ToString();
    }

    public static string FormatSmsCsv(IReadOnlyList<PimSmsEntry> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var sb = new StringBuilder();
        CsvWriterHelper.AppendCsvRow(sb, "Address", "TimestampUtc", "Type", "Body");
        foreach (var m in messages)
        {
            var ts = m.DateUnixMs is { } ms
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                : string.Empty;
            CsvWriterHelper.AppendCsvRow(sb, m.Address, ts, m.MessageType, m.Body);
        }

        return sb.ToString();
    }

    public static string FormatCallLogsCsv(IReadOnlyList<PimCallLogEntry> callLogs)
    {
        ArgumentNullException.ThrowIfNull(callLogs);
        var sb = new StringBuilder();
        CsvWriterHelper.AppendCsvRow(sb, "Number", "CachedName", "TimestampUtc", "DurationSeconds", "CallType");
        foreach (var c in callLogs)
        {
            var ts = c.DateUnixMs is { } ms
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                : string.Empty;
            var dur = c.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            CsvWriterHelper.AppendCsvRow(sb, c.Number, c.CachedName, ts, dur, c.CallType);
        }

        return sb.ToString();
    }

    private async Task<Result<PimExportSummary>> ExportCoreAsync(
        string serial,
        string destinationJsonPath,
        bool includeContacts,
        bool includeSms,
        bool includeCallLogs,
        bool maskSerialInOutput,
        bool writeCsvCompanions,
        CancellationToken cancellationToken)
    {
        if (!includeContacts && !includeSms && !includeCallLogs)
        {
            return Result<PimExportSummary>.Failure(ErrorCode.ValidationFailed, "Select at least one PIM dataset (Contacts, SMS, or Call Logs).");
        }

        if (string.IsNullOrWhiteSpace(destinationJsonPath) || !Path.IsPathFullyQualified(destinationJsonPath))
        {
            return Result<PimExportSummary>.Failure(ErrorCode.ValidationFailed, "Choose an absolute destination .json file path.");
        }

        if (!DeviceSerial.TryCreate(serial, out var parsedSerial))
        {
            return Result<PimExportSummary>.Failure(ErrorCode.ValidationFailed, "Invalid device serial.");
        }

        var validatedSerial = parsedSerial.Value;
        var device = deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, validatedSerial.Value, StringComparison.Ordinal));
        if (device is null)
        {
            return Result<PimExportSummary>.Failure(ErrorCode.DeviceNotFound, $"Device '{validatedSerial.Value}' is no longer connected.");
        }

        if (device.Engine != DeviceEngine.Adb || device.Status != DeviceStatus.Online || device.Mode != DeviceMode.System)
        {
            return Result<PimExportSummary>.Failure(ErrorCode.DeviceOffline, "PIM export requires an online ADB device in System mode.");
        }

        if (device.ConnectionType != ConnectionType.Usb)
        {
            return Result<PimExportSummary>.Failure(
                ErrorCode.PermissionDenied,
                $"USB-only security policy: PIM export is disabled over {device.ConnectionType}. Reconnect via USB cable.");
        }

        var kinds = new List<string>();
        if (includeContacts) kinds.Add("Contacts");
        if (includeSms) kinds.Add("SMS Messages");
        if (includeCallLogs) kinds.Add("Call Logs");

        var confirmed = await confirmationService.ConfirmAsync(
            new ConfirmationRequest
            {
                Title = "Confirm Local USB Personal Data (PIM) Export",
                Message = $"Read and export {string.Join(", ", kinds)} from '{device.DisplayName}' over USB?",
                Risk = RiskLevel.High,
                DataLossPossible = false,
                ConfirmButtonText = writeCsvCompanions ? "Export JSON + CSV" : "Export Local JSON",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    writeCsvCompanions
                        ? $"Destination JSON + companion CSV files: {destinationJsonPath}"
                        : $"Destination file: {destinationJsonPath}",
                    "Privacy notice: Exported Contacts, SMS, and Call Logs contain unencrypted personal data saved only to the local export path above.",
                    "DroidForge never copies or stores PIM content in SQLite or external telemetry.",
                ],
            },
            cancellationToken).ConfigureAwait(false);

        if (!confirmed)
        {
            return Result<PimExportSummary>.Failure(ErrorCode.ConfirmationDeclined, "USB PIM export was cancelled by user.");
        }

        IReadOnlyList<PimContactEntry> contacts = [];
        IReadOnlyList<PimSmsEntry> sms = [];
        IReadOnlyList<PimCallLogEntry> callLogs = [];

        var contactsSatisfiedByCompanion = false;
        var smsSatisfiedByCompanion = false;
        var callLogsSatisfiedByCompanion = false;

        if (companionSessionService is not null)
        {
            var sessionRes = await companionSessionService.OpenVerifiedSessionAsync(validatedSerial.Value, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!sessionRes.IsSuccess)
            {
                logger?.LogInformation(
                    "PIM export falling back to ADB content queries on {Serial}: companion DFCP unavailable ({Reason}).",
                    SerialMasker.Mask(validatedSerial.Value),
                    sessionRes.Error.Message);
            }
            else
            {
                await using var session = sessionRes.Value;
                var capsRes = await session.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                if (!capsRes.IsSuccess)
                {
                    logger?.LogWarning(
                        "Companion DFCP capabilities check failed during PIM export on {Serial}: {Reason}",
                        SerialMasker.Mask(validatedSerial.Value),
                        capsRes.Error.Message);
                }
                else
                {
                    if (includeContacts && capsRes.Value.ContactsGranted)
                    {
                        var companionContacts = await session.ExportContactsAsync(cancellationToken).ConfigureAwait(false);
                        if (companionContacts.IsSuccess)
                        {
                            contacts = companionContacts.Value;
                            contactsSatisfiedByCompanion = true;
                        }
                        else
                        {
                            logger?.LogWarning("Companion pim.contacts.export failed on {Serial}: {Reason}", SerialMasker.Mask(validatedSerial.Value), companionContacts.Error.Message);
                        }
                    }

                    if (includeSms && capsRes.Value.SmsGranted)
                    {
                        var companionSms = await session.ExportSmsAsync(cancellationToken).ConfigureAwait(false);
                        if (companionSms.IsSuccess)
                        {
                            sms = companionSms.Value;
                            smsSatisfiedByCompanion = true;
                        }
                        else
                        {
                            logger?.LogWarning("Companion pim.sms.export failed on {Serial}: {Reason}", SerialMasker.Mask(validatedSerial.Value), companionSms.Error.Message);
                        }
                    }

                    if (includeCallLogs && capsRes.Value.CallLogGranted)
                    {
                        var companionCalls = await session.ExportCallLogsAsync(cancellationToken).ConfigureAwait(false);
                        if (companionCalls.IsSuccess)
                        {
                            callLogs = companionCalls.Value;
                            callLogsSatisfiedByCompanion = true;
                        }
                        else
                        {
                            logger?.LogWarning("Companion pim.calllog.export failed on {Serial}: {Reason}", SerialMasker.Mask(validatedSerial.Value), companionCalls.Error.Message);
                        }
                    }
                }
            }
        }

        if (includeContacts && !contactsSatisfiedByCompanion)
        {
            var res = await adbClient.QueryContentProviderAsync(validatedSerial, PimDataKind.Contacts, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return Result<PimExportSummary>.Failure(res.Error);
            }

            contacts = PimContentQueryParser.ParseContacts(res.Value);
        }

        if (includeSms && !smsSatisfiedByCompanion)
        {
            var res = await adbClient.QueryContentProviderAsync(validatedSerial, PimDataKind.SmsMessages, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return Result<PimExportSummary>.Failure(res.Error);
            }

            sms = PimContentQueryParser.ParseSmsMessages(res.Value);
        }

        if (includeCallLogs && !callLogsSatisfiedByCompanion)
        {
            var res = await adbClient.QueryContentProviderAsync(validatedSerial, PimDataKind.CallLogs, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return Result<PimExportSummary>.Failure(res.Error);
            }

            callLogs = PimContentQueryParser.ParseCallLogs(res.Value);
        }

        var finalPath = destinationJsonPath.Trim();
        if (!finalPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            finalPath += ".json";
        }

        var dir = Path.GetDirectoryName(finalPath);
        var fileName = Path.GetFileName(finalPath);
        string? containErr = null;
        if (string.IsNullOrWhiteSpace(dir)
            || !LocalDestinationGuard.TryResolveContainedPath(dir, [fileName], out finalPath, out containErr)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(dir, finalPath, out containErr))
        {
            return Result<PimExportSummary>.Failure(
                ErrorCode.ValidationFailed,
                containErr ?? "PIM export destination path failed safety validation.");
        }

        Directory.CreateDirectory(dir);

        var bundle = new PimExportBundle(
            maskSerialInOutput ? SerialMasker.Mask(validatedSerial.Value) : validatedSerial.Value,
            _timeProvider.GetUtcNow(),
            contacts,
            sms,
            callLogs);

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle, JsonOptions));
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        await AtomicFileWriter.WriteAllBytesAsync(finalPath, bytes, cancellationToken).ConfigureAwait(false);

        List<string>? csvPaths = null;
        if (writeCsvCompanions)
        {
            csvPaths = [];
            var safeParentDir = Path.GetDirectoryName(finalPath)!;
            var stemName = Path.GetFileNameWithoutExtension(finalPath);

            if (includeContacts)
            {
                var r = await WriteSafeCompanionCsvAsync(safeParentDir, $"{stemName}-contacts.csv", FormatContactsCsv(contacts), cancellationToken).ConfigureAwait(false);
                if (!r.IsSuccess) return Result<PimExportSummary>.Failure(r.Error);
                csvPaths.Add(r.Value);
            }

            if (includeSms)
            {
                var r = await WriteSafeCompanionCsvAsync(safeParentDir, $"{stemName}-sms.csv", FormatSmsCsv(sms), cancellationToken).ConfigureAwait(false);
                if (!r.IsSuccess) return Result<PimExportSummary>.Failure(r.Error);
                csvPaths.Add(r.Value);
            }

            if (includeCallLogs)
            {
                var r = await WriteSafeCompanionCsvAsync(safeParentDir, $"{stemName}-calls.csv", FormatCallLogsCsv(callLogs), cancellationToken).ConfigureAwait(false);
                if (!r.IsSuccess) return Result<PimExportSummary>.Failure(r.Error);
                csvPaths.Add(r.Value);
            }
        }

        return Result<PimExportSummary>.Success(new PimExportSummary(
            finalPath,
            contacts.Count,
            sms.Count,
            callLogs.Count,
            sha256,
            csvPaths));
    }

    private static async Task<Result<string>> WriteSafeCompanionCsvAsync(
        string parentDirectory,
        string csvFileName,
        string csvContent,
        CancellationToken cancellationToken)
    {
        if (!LocalDestinationGuard.TryResolveContainedPath(parentDirectory, [csvFileName], out var safeCsvPath, out var err)
            || !LocalDestinationGuard.TryEnsureNoReparsePointEscape(parentDirectory, safeCsvPath, out err))
        {
            return Result<string>.Failure(ErrorCode.ValidationFailed, err ?? $"Companion CSV path '{csvFileName}' failed safety validation.");
        }

        await AtomicFileWriter.WriteAllBytesAsync(safeCsvPath, Encoding.UTF8.GetBytes(csvContent), cancellationToken).ConfigureAwait(false);
        return Result<string>.Success(safeCsvPath);
    }
}
