using DroidForge.Application.Services;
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
}
