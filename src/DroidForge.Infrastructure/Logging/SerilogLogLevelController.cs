using DroidForge.Core.Interfaces;
using Serilog.Core;
using Serilog.Events;

namespace DroidForge.Infrastructure.Logging;

/// <summary>
/// Controls a shared Serilog <see cref="LoggingLevelSwitch"/> to toggle verbose <c>Debug</c>
/// logging for DFCP, ADB, and FFmpeg pipelines on the fly without restarting DroidForge.
/// </summary>
public sealed class SerilogLogLevelController : ILogLevelController
{
    private readonly LoggingLevelSwitch _levelSwitch;

    public SerilogLogLevelController(LoggingLevelSwitch? levelSwitch = null)
    {
        _levelSwitch = levelSwitch ?? new LoggingLevelSwitch(LogEventLevel.Information);
    }

    public LoggingLevelSwitch LevelSwitch => _levelSwitch;

    public bool IsVerboseEnabled => _levelSwitch.MinimumLevel <= LogEventLevel.Debug;

    public event EventHandler<bool>? VerboseChanged;

    public void SetVerbose(bool enabled)
    {
        var target = enabled ? LogEventLevel.Debug : LogEventLevel.Information;
        if (_levelSwitch.MinimumLevel == target)
        {
            return;
        }

        _levelSwitch.MinimumLevel = target;
        VerboseChanged?.Invoke(this, enabled);
    }
}
