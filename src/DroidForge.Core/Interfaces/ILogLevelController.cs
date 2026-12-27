namespace DroidForge.Core.Interfaces;

/// <summary>
/// Runtime controller for switching diagnostic verbosity between standard (<c>Information</c>)
/// and verbose (<c>Debug</c>) levels across live buffers and file logs without restarting.
/// </summary>
public interface ILogLevelController
{
    bool IsVerboseEnabled { get; }

    event EventHandler<bool>? VerboseChanged;

    void SetVerbose(bool enabled);
}
