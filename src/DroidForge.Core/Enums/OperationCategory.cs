namespace DroidForge.Core.Enums;

/// <summary>Functional category of an operation, used for history filtering and conflict policies.</summary>
public enum OperationCategory
{
    Discovery = 0,
    Diagnostics,
    Connection,
    Maintenance,
    FileTransfer,
    Applications,
    Backup,
    Firmware,
    Recovery,
    Unlock,
}
