using DroidForge.Application.Services;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace DroidForge.Infrastructure.Logging;

/// <summary>
/// Thread-safe bounded Serilog sink that buffers startup log events in memory until
/// <see cref="ActivateFileSink"/> initializes the rolling file sink on the settled
/// effective log directory (post legacy-data migration and settings load).
/// </summary>
public sealed class DeferredFileLogSink : ILogEventSink, IDisposable
{
    public const int DefaultMaxBufferedEvents = 2048;

    private readonly Lock _sync = new();
    private readonly Queue<LogEvent> _buffer = new();
    private readonly ILiveLogBuffer? _liveLogBuffer;
    private readonly int _maxBufferedEvents;
    private readonly Func<string, int, ILogEventSink>? _customSinkFactory;

    private ILogEventSink? _innerSink;
    private bool _activationAttempted;
    private bool _disposed;
    private int _droppedEventCount;

    public DeferredFileLogSink(
        ILiveLogBuffer? liveLogBuffer = null,
        int maxBufferedEvents = DefaultMaxBufferedEvents,
        Func<string, int, ILogEventSink>? customSinkFactory = null)
    {
        if (maxBufferedEvents < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferedEvents), "Buffer capacity must be at least 1.");
        }

        _liveLogBuffer = liveLogBuffer;
        _maxBufferedEvents = maxBufferedEvents;
        _customSinkFactory = customSinkFactory;
    }

    public int DroppedEventCount
    {
        get
        {
            lock (_sync)
            {
                return _droppedEventCount;
            }
        }
    }

    public bool IsFileSinkActive
    {
        get
        {
            lock (_sync)
            {
                return _innerSink is not null;
            }
        }
    }

    public string? ActivationError { get; private set; }

    public void Emit(LogEvent logEvent)
    {
        if (logEvent is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_innerSink is not null)
            {
                _innerSink.Emit(logEvent);
                return;
            }

            if (_activationAttempted)
            {
                return;
            }

            if (_buffer.Count >= _maxBufferedEvents)
            {
                _buffer.Dequeue();
                _droppedEventCount++;
            }

            _buffer.Enqueue(logEvent);
        }
    }

    public bool ActivateFileSink(string logDirectory, int retentionDays = 14)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            if (_activationAttempted)
            {
                return _innerSink is not null;
            }

            _activationAttempted = true;
            ILogEventSink? createdSink = null;

            try
            {
                createdSink = _customSinkFactory is not null
                    ? _customSinkFactory(logDirectory, retentionDays)
                    : CreateRollingFileSink(logDirectory, retentionDays);

                while (_buffer.Count > 0)
                {
                    createdSink.Emit(_buffer.Dequeue());
                }

                if (_droppedEventCount > 0)
                {
                    var overflowMsg = $"Startup log buffer capacity ({_maxBufferedEvents}) exceeded before file sink activation; {_droppedEventCount} earlier startup event(s) were omitted from disk logs.";
                    createdSink.Emit(CreateSyntheticWarning(overflowMsg));
                    _liveLogBuffer?.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warning, "Logging", overflowMsg));
                }

                _innerSink = createdSink;
                ActivationError = null;
                return true;
            }
            catch (Exception ex)
            {
                (createdSink as IDisposable)?.Dispose();
                _innerSink = null;
                _buffer.Clear();
                ActivationError = ex.Message;
                _liveLogBuffer?.Append(new LiveLogEntry(
                    DateTimeOffset.UtcNow,
                    LiveLogSeverity.Warning,
                    "Logging",
                    $"File logging unavailable at '{logDirectory}': {ex.Message}. Continuing with in-memory logging."));
                return false;
            }
        }
    }

    public void Dispose()
    {
        ILogEventSink? toDispose;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _buffer.Clear();
            toDispose = _innerSink;
            _innerSink = null;
        }

        (toDispose as IDisposable)?.Dispose();
    }

    private static ILogEventSink CreateRollingFileSink(string logDirectory, int retentionDays)
    {
        Directory.CreateDirectory(logDirectory);
        var logFilePattern = Path.Combine(logDirectory, "droidforge-.log");
        return new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.File(
                path: logFilePattern,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: Math.Clamp(retentionDays, 1, 365),
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] ({SourceContext}) {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    private static LogEvent CreateSyntheticWarning(string message)
    {
        var template = new MessageTemplateParser().Parse(message);
        return new LogEvent(
            DateTimeOffset.Now,
            LogEventLevel.Warning,
            exception: null,
            template,
            [new LogEventProperty("SourceContext", new ScalarValue("DroidForge.Logging"))]);
    }
}
