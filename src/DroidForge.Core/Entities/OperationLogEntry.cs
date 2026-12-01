namespace DroidForge.Core.Entities;

/// <summary>An audit log line belonging to an operation.</summary>
public sealed record OperationLogEntry(DateTimeOffset Timestamp, OperationLogLevel Level, string Message);

/// <summary>Severity of an operation audit log entry.</summary>
public enum OperationLogLevel
{
    Information = 0,
    Warning,
    Error,
}
