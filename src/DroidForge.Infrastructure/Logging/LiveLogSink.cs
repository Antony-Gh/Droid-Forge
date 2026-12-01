using DroidForge.Application.Services;
using DroidForge.Infrastructure.Security;
using Serilog.Core;
using Serilog.Events;

namespace DroidForge.Infrastructure.Logging;

/// <summary>Serilog sink that forwards structured log events into <see cref="ILiveLogBuffer"/> for Advanced Mode inspection.</summary>
public sealed class LiveLogSink(ILiveLogBuffer buffer) : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        if (logEvent is null)
        {
            return;
        }

        var severity = logEvent.Level switch
        {
            LogEventLevel.Verbose or LogEventLevel.Debug => LiveLogSeverity.Debug,
            LogEventLevel.Information => LiveLogSeverity.Information,
            LogEventLevel.Warning => LiveLogSeverity.Warning,
            _ => LiveLogSeverity.Error,
        };

        var source = "DroidForge";
        if (logEvent.Properties.TryGetValue("SourceContext", out var sourceValue)
            && sourceValue is ScalarValue { Value: string sourceName }
            && !string.IsNullOrWhiteSpace(sourceName))
        {
            var lastDot = sourceName.LastIndexOf('.');
            source = lastDot >= 0 && lastDot < sourceName.Length - 1 ? sourceName[(lastDot + 1)..] : sourceName;
        }

        var rendered = LogSanitizer.Sanitize(logEvent.RenderMessage(), 1024);
        if (logEvent.Exception is not null)
        {
            rendered = $"{rendered} ({logEvent.Exception.GetType().Name}: {LogSanitizer.Sanitize(logEvent.Exception.Message, 256)})";
        }

        buffer.Append(new LiveLogEntry(logEvent.Timestamp, severity, source, rendered));
    }
}
