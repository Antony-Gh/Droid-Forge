using DroidForge.Core.Enums;

namespace DroidForge.Core.Entities;

/// <summary>Defines the allowed operation lifecycle transitions.</summary>
public static class OperationStateMachine
{
    private static readonly Dictionary<OperationState, OperationState[]> Allowed = new()
    {
        [OperationState.Created] = [OperationState.Validating, OperationState.Failed, OperationState.Cancelled],
        [OperationState.Validating] = [OperationState.WaitingForConfirmation, OperationState.Running, OperationState.Failed, OperationState.Cancelled],
        [OperationState.WaitingForConfirmation] = [OperationState.Running, OperationState.Failed, OperationState.Cancelled],
        [OperationState.Running] = [OperationState.Verifying, OperationState.Completed, OperationState.Failed, OperationState.Cancelled],
        [OperationState.Verifying] = [OperationState.Completed, OperationState.Failed, OperationState.Cancelled],
        [OperationState.Completed] = [],
        [OperationState.Failed] = [],
        [OperationState.Cancelled] = [],
    };

    public static bool CanTransition(OperationState from, OperationState to) =>
        Allowed.TryGetValue(from, out var targets) && Array.IndexOf(targets, to) >= 0;

    public static bool IsTerminal(OperationState state) =>
        state is OperationState.Completed or OperationState.Failed or OperationState.Cancelled;
}
