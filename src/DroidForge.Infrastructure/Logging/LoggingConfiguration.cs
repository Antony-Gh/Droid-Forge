using DroidForge.Application.Services;
using DroidForge.Platform.Abstractions;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace DroidForge.Infrastructure.Logging;

public static class LoggingConfiguration
{
    public static LoggerConfiguration CreateLoggerConfiguration(
        IPlatformService platformService,
        ILiveLogBuffer liveLogBuffer,
        int retentionDays = 14,
        DeferredFileLogSink? deferredFileSink = null,
        LoggingLevelSwitch? levelSwitch = null)
    {
        ArgumentNullException.ThrowIfNull(platformService);
        ArgumentNullException.ThrowIfNull(liveLogBuffer);

        var config = new LoggerConfiguration();
        config = levelSwitch is not null
            ? config.MinimumLevel.ControlledBy(levelSwitch)
            : config.MinimumLevel.Information();

        config = config
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Sink(new LiveLogSink(liveLogBuffer));

        if (deferredFileSink is not null)
        {
            return config.WriteTo.Sink(deferredFileSink);
        }

        try
        {
            Directory.CreateDirectory(platformService.LogDirectory);
            var logFilePattern = Path.Combine(platformService.LogDirectory, "droidforge-.log");
            config = config.WriteTo.File(
                path: logFilePattern,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: Math.Clamp(retentionDays, 1, 365),
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] ({SourceContext}) {Message:lj}{NewLine}{Exception}");
        }
        catch
        {
            // If the log directory cannot be created (e.g., read-only volume), continue with in-memory logging rather than crashing startup.
        }

        return config;
    }
}
