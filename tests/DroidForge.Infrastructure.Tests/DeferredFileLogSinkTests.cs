using System.IO.Compression;
using DroidForge.Application.Services;
using DroidForge.Infrastructure.Logging;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace DroidForge.Infrastructure.Tests;

public sealed class DeferredFileLogSinkTests : IDisposable
{
    private readonly string _tempRoot;

    public DeferredFileLogSinkTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "droidforge-logsink-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void ActivateFileSink_ReplaysStartupEventsInOrderAndPreservesExistingLogs()
    {
        var logsDir = Path.Combine(_tempRoot, "logs");
        Directory.CreateDirectory(logsDir);
        var existingDailyLog = Path.Combine(logsDir, $"droidforge-{DateTime.Now:yyyyMMdd}.log");
        File.WriteAllText(existingDailyLog, "PREEXISTING-LINE" + Environment.NewLine);

        var liveBuffer = new LiveLogBuffer(100);
        using var sink = new DeferredFileLogSink(liveBuffer, maxBufferedEvents: 64);

        sink.Emit(CreateEvent("startup-1"));
        sink.Emit(CreateEvent("startup-2"));
        Assert.False(sink.IsFileSinkActive);

        Assert.True(sink.ActivateFileSink(logsDir, retentionDays: 21));
        Assert.True(sink.IsFileSinkActive);
        Assert.Equal(0, sink.DroppedEventCount);

        sink.Emit(CreateEvent("post-3"));
        sink.Dispose(); // Flushes underlying Serilog file writer cleanly.

        var written = File.ReadAllText(existingDailyLog);
        var idxExisting = written.IndexOf("PREEXISTING-LINE", StringComparison.Ordinal);
        var idx1 = written.IndexOf("startup-1", StringComparison.Ordinal);
        var idx2 = written.IndexOf("startup-2", StringComparison.Ordinal);
        var idx3 = written.IndexOf("post-3", StringComparison.Ordinal);

        Assert.True(idxExisting >= 0);
        Assert.True(idx1 > idxExisting);
        Assert.True(idx2 > idx1);
        Assert.True(idx3 > idx2);
    }

    [Fact]
    public void ActivateFileSink_RecordsOverflowDropsExplicitlyWhenCapacityExceeded()
    {
        var logsDir = Path.Combine(_tempRoot, "overflow-logs");
        var liveBuffer = new LiveLogBuffer(100);
        using var sink = new DeferredFileLogSink(liveBuffer, maxBufferedEvents: 3);

        for (var i = 1; i <= 5; i++)
        {
            sink.Emit(CreateEvent($"msg-{i}"));
        }

        Assert.Equal(2, sink.DroppedEventCount);
        Assert.True(sink.ActivateFileSink(logsDir, retentionDays: 14));
        sink.Dispose();

        var logFile = Assert.Single(Directory.GetFiles(logsDir, "droidforge-*.log"));
        var content = File.ReadAllText(logFile);
        Assert.DoesNotContain("msg-1", content);
        Assert.DoesNotContain("msg-2", content);
        Assert.Contains("msg-3", content);
        Assert.Contains("msg-4", content);
        Assert.Contains("msg-5", content);
        Assert.Contains("2 earlier startup event(s) were omitted", content);
        Assert.Contains(liveBuffer.Entries, e => e.Severity == LiveLogSeverity.Warning && e.Message.Contains("2 earlier startup event(s)", StringComparison.Ordinal));
    }

    [Fact]
    public void ActivateFileSink_FailureToOpenSinkDoesNotThrowAndNotifiesLiveBuffer()
    {
        var liveBuffer = new LiveLogBuffer(50);
        using var sink = new DeferredFileLogSink(
            liveBuffer,
            maxBufferedEvents: 10,
            customSinkFactory: (_, _) => throw new UnauthorizedAccessException("Read-only log volume"));

        sink.Emit(CreateEvent("startup-msg"));
        var ok = sink.ActivateFileSink(Path.Combine(_tempRoot, "unwritable"), retentionDays: 7);

        Assert.False(ok);
        Assert.False(sink.IsFileSinkActive);
        Assert.Contains("Read-only log volume", sink.ActivationError);
        Assert.Contains(liveBuffer.Entries, e => e.Severity == LiveLogSeverity.Warning && e.Message.Contains("Read-only log volume", StringComparison.Ordinal));

        // Subsequent emits and idempotent re-activation attempts remain safe no-ops.
        sink.Emit(CreateEvent("after-fail"));
        Assert.False(sink.ActivateFileSink(Path.Combine(_tempRoot, "unwritable"), retentionDays: 7));
    }

    private static LogEvent CreateEvent(string message)
    {
        var template = new MessageTemplateParser().Parse(message);
        return new LogEvent(
            DateTimeOffset.Now,
            LogEventLevel.Information,
            exception: null,
            template,
            [new LogEventProperty("SourceContext", new ScalarValue("DroidForge.Test"))]);
    }
}
