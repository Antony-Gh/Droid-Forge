namespace DroidForge.Application.Operations;

/// <summary>Execution context supplied to an operation while it is running.</summary>
public interface IOperationContext
{
    Guid OperationId { get; }

    CancellationToken CancellationToken { get; }

    void ReportProgress(double? percent, string? statusMessage = null);

    void LogInfo(string message);

    void LogWarning(string message);

    void LogError(string message);
}
