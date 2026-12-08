using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;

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
}

/// <summary>
/// Consent-gated, USB-only exporter for Android Contacts, SMS, and Call Logs via
/// strict allowlisted <c>adb shell content query</c> invocations. Never persists PII to SQLite or uploads telemetry.
/// </summary>
public sealed class PimSyncService(
    IAdbClient adbClient,
    IDeviceRegistry deviceRegistry,
    IConfirmationService confirmationService,
    TimeProvider? timeProvider = null) : IPimSyncService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<Result<PimExportSummary>> ExportUsbPimBundleAsync(
        string serial,
        string destinationJsonPath,
        bool includeContacts = true,
        bool includeSms = true,
        bool includeCallLogs = true,
        bool maskSerialInOutput = false,
        CancellationToken cancellationToken = default)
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
                ConfirmButtonText = "Export Local JSON",
                DeviceSerial = validatedSerial.Value,
                DeviceName = device.DisplayName,
                Details =
                [
                    $"Destination file: {destinationJsonPath}",
                    "Privacy notice: Exported Contacts, SMS, and Call Logs contain unencrypted personal data saved only to the file above.",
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

        if (includeContacts)
        {
            var res = await adbClient.QueryContentProviderAsync(validatedSerial, PimDataKind.Contacts, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return Result<PimExportSummary>.Failure(res.Error);
            }

            contacts = PimContentQueryParser.ParseContacts(res.Value);
        }

        if (includeSms)
        {
            var res = await adbClient.QueryContentProviderAsync(validatedSerial, PimDataKind.SmsMessages, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return Result<PimExportSummary>.Failure(res.Error);
            }

            sms = PimContentQueryParser.ParseSmsMessages(res.Value);
        }

        if (includeCallLogs)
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
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var bundle = new PimExportBundle(
            maskSerialInOutput ? SerialMasker.Mask(validatedSerial.Value) : validatedSerial.Value,
            _timeProvider.GetUtcNow(),
            contacts,
            sms,
            callLogs);

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle, JsonOptions));
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var tempPath = $"{finalPath}.{Guid.NewGuid():N}.droidforge.part";
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        return Result<PimExportSummary>.Success(new PimExportSummary(
            finalPath,
            contacts.Count,
            sms.Count,
            callLogs.Count,
            sha256));
    }
}
