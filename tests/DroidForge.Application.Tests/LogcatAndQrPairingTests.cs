using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class LogcatAndQrPairingTests
{
    [Fact]
    public void LogcatRingBuffer_ParsesThreadtimeRedactsSecretsEvictsOldestAndFilters()
    {
        var buffer = new LogcatRingBuffer(capacity: 10);

        // Append 12 entries so oldest 2 are evicted by fixed ring capacity
        for (var i = 0; i < 12; i++)
        {
            var level = i switch
            {
                10 => "E",
                11 => "W",
                _ => "D",
            };
            var extra = i switch
            {
                10 => "Authorization: Bearer supersecretjwt123456",
                11 => "email=user@example.com serial=DEV999 msg-11",
                _ => $"msg-{i:D2}",
            };
            buffer.AppendLine($"12-07 01:23:45.678  1234  5678 {level} MyTag   : {extra}", applyPrivacyRedaction: true, deviceSerial: "DEV999");
        }

        Assert.Equal(10, buffer.Count);
        Assert.True(buffer.RedactedMatchCount >= 2);

        // Verbose+ returns all 10 remaining (oldest 00 and 01 evicted)
        var (allText, matchedAll, total, _) = buffer.QueryFiltered(LogcatSeverityLevel.Verbose, filterQuery: null);
        Assert.Equal(10, total);
        Assert.Equal(10, matchedAll);
        Assert.DoesNotContain("msg-00", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("msg-01", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecretjwt123456", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("user@example.com", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("DEV999", allText, StringComparison.Ordinal);

        // Warning+ returns only Warning and Error lines
        var (warnText, matchedWarn, _, _) = buffer.QueryFiltered(LogcatSeverityLevel.Warning, filterQuery: null);
        Assert.Equal(2, matchedWarn);
        Assert.Contains("MyTag", warnText, StringComparison.Ordinal);

        // Keyword filter narrows down further
        var (_, matchedKw, _, _) = buffer.QueryFiltered(LogcatSeverityLevel.Warning, filterQuery: "msg-11");
        Assert.Equal(1, matchedKw);

        // Parser extracts structured fields
        var parsed = LogcatRingBuffer.ParseThreadtimeLine("12-07 01:23:45.678  4321  8765 E CrashTag: Fatal failure");
        Assert.Equal(4321, parsed.ProcessId);
        Assert.Equal(8765, parsed.ThreadId);
        Assert.Equal(LogcatSeverityLevel.Error, parsed.Level);
        Assert.Equal("CrashTag", parsed.Tag);
        Assert.Equal("Fatal failure", parsed.Message);
    }

    [Fact]
    public void WirelessQrPairingPayload_AndQrCodeMatrixEncoder_GenerateValidScannableMatrix()
    {
        var payload = WirelessQrPairingPayload.CreateEphemeral();
        Assert.StartsWith("ADB_WIFI_", payload.ServiceName, StringComparison.Ordinal);
        Assert.StartsWith($"WIFI:T:ADB;S:{payload.ServiceName};P:{payload.Password};;", payload.QrText, StringComparison.Ordinal);
        Assert.Equal(10, payload.Password.Length);

        var matrix = QrCodeMatrixEncoder.Encode(payload.QrText);
        var size = matrix.GetLength(0);
        Assert.Equal(size, matrix.GetLength(1));
        Assert.InRange(size, 29, 41); // V3..V6 for ~44-byte ADB QR payload

        // Verify top-left, top-right, and bottom-left 7x7 finder outer ring (all dark) & center 3x3 (all dark)
        static void AssertFinderAt(bool[,] m, int top, int left)
        {
            for (var i = 0; i < 7; i++)
            {
                Assert.True(m[top, left + i]);
                Assert.True(m[top + 6, left + i]);
                Assert.True(m[top + i, left]);
                Assert.True(m[top + i, left + 6]);
            }

            for (var r = 1; r <= 5; r++)
            {
                for (var c = 1; c <= 5; c++)
                {
                    var expectedDark = r is >= 2 and <= 4 && c is >= 2 and <= 4;
                    Assert.Equal(expectedDark, m[top + r, left + c]);
                }
            }
        }

        AssertFinderAt(matrix, 0, 0);
        AssertFinderAt(matrix, 0, size - 7);
        AssertFinderAt(matrix, size - 7, 0);

        // Dark module invariant at (size - 8, 8)
        Assert.True(matrix[size - 8, 8]);

        var pathData = QrCodeMatrixEncoder.ToPathGeometryData(matrix, quietZone: 2);
        Assert.StartsWith("M", pathData, StringComparison.Ordinal);
        Assert.Contains("v1h-", pathData, StringComparison.Ordinal);
    }

    [Fact]
    public void TryFindMatchingConnectEndpoint_MatchesOnlyTlsConnectForPairedHost()
    {
        var services = new List<MdnsWirelessService>
        {
            new()
            {
                InstanceName = "ADB_WIFI_999",
                ServiceType = "_adb-tls-pairing._tcp.",
                Kind = WirelessServiceKind.TlsPairing,
                Endpoint = "192.168.1.55:39123",
            },
            new()
            {
                InstanceName = "other-phone",
                ServiceType = "_adb-tls-connect._tcp.",
                Kind = WirelessServiceKind.TlsConnect,
                Endpoint = "192.168.1.99:41001",
            },
            new()
            {
                InstanceName = "target-phone",
                ServiceType = "_adb-tls-connect._tcp.",
                Kind = WirelessServiceKind.TlsConnect,
                Endpoint = "192.168.1.55:42119",
            },
        };

        var matched = DeviceMaintenanceService.TryFindMatchingConnectEndpoint("192.168.1.55:39123", services);
        Assert.NotNull(matched);
        Assert.Equal("192.168.1.55:42119", matched!.Endpoint);

        // No connect match on mismatched host
        var noMatch = DeviceMaintenanceService.TryFindMatchingConnectEndpoint("10.0.0.8:37000", services);
        Assert.Null(noMatch);
    }

    [Fact]
    public void LogcatRingBuffer_StructuredTokensAndCrashAnrParser_WorkCleanly()
    {
        var buffer = new LogcatRingBuffer(capacity: 20);
        buffer.AppendLine("12-07 01:30:00.001  1201  1202 E ActivityManager: ANR in com.example.shop reason=Broadcast timeout", false);
        buffer.AppendLine("12-07 01:30:00.002  1201  1202 D ActivityManager: minor debug noise", false);
        buffer.AppendLine("12-07 01:30:00.003  5555  5556 E NoisyVendor: spurious error", false);

        var (text, matched, _, _) = buffer.QueryFiltered(
            LogcatSeverityLevel.Verbose,
            "tag:ActivityManager -tag:Noisy pid:1201 package:com.example.shop level:W");
        Assert.Equal(1, matched);
        Assert.Contains("ANR in com.example.shop", text, StringComparison.Ordinal);

        var report = AppProfilerAndUiParser.ParseCrashAnrDiagnostics(
            serial: "RF8SER999",
            filterPackage: "com.example.shop",
            dropboxOutput: "2026-12-07 01:30:00 data_app_anr\nProcess: com.example.shop\nSubject: Input dispatching timed out user=bob@example.com serial=RF8SER999\n========================================",
            exitInfoOutput: "proc=com.example.shop reason=REASON_ANR description=Input timeout",
            crashLogOutput: "12-07 01:30:01.000  1201  1202 E AndroidRuntime: FATAL EXCEPTION: main\nProcess: com.example.shop, PID: 1201\nBearer secret_jwt_token_value_1234",
            applyPrivacyRedaction: true,
            capturedAt: DateTimeOffset.UtcNow);

        Assert.Equal(3, report.Events.Count);
        Assert.True(report.PrivacyRedacted);
        Assert.True(report.RedactedMatches >= 2);
        Assert.DoesNotContain("bob@example.com", report.RawReport, StringComparison.Ordinal);
        Assert.DoesNotContain("RF8SER999", report.RawReport, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_EMAIL]", report.RawReport, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_SERIAL]", report.RawReport, StringComparison.Ordinal);
    }
}
