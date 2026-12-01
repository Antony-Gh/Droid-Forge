namespace DroidForge.Core.Enums;

/// <summary>Lifecycle states of a device operation.</summary>
public enum OperationState
{
    Created = 0,
    Validating,
    WaitingForConfirmation,
    Running,
    Verifying,
    Completed,
    Failed,
    Cancelled,
}
