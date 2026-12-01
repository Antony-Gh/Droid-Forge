using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;

namespace DroidForge.Application.Operations;

/// <summary>Describes an operation that produces a <see cref="Result"/>.</summary>
public sealed record OperationDefinition
{
    public required string Name { get; init; }

    public required OperationCategory Category { get; init; }

    public RiskLevel Risk { get; init; } = RiskLevel.None;

    public string? DeviceSerial { get; init; }

    public DeviceLockMode LockMode { get; init; } = DeviceLockMode.None;

    public TimeSpan? Timeout { get; init; }

    public ConfirmationRequest? Confirmation { get; init; }

    public Func<CancellationToken, Task<Result>>? ValidateAsync { get; init; }

    public required Func<IOperationContext, Task<Result>> ExecuteAsync { get; init; }

    public Func<IOperationContext, Task<Result>>? VerifyAsync { get; init; }
}

/// <summary>Describes an operation that produces a <see cref="Result{T}"/>.</summary>
public sealed record OperationDefinition<T>
{
    public required string Name { get; init; }

    public required OperationCategory Category { get; init; }

    public RiskLevel Risk { get; init; } = RiskLevel.None;

    public string? DeviceSerial { get; init; }

    public DeviceLockMode LockMode { get; init; } = DeviceLockMode.None;

    public TimeSpan? Timeout { get; init; }

    public ConfirmationRequest? Confirmation { get; init; }

    public Func<CancellationToken, Task<Result>>? ValidateAsync { get; init; }

    public required Func<IOperationContext, Task<Result<T>>> ExecuteAsync { get; init; }

    public Func<IOperationContext, T, Task<Result>>? VerifyAsync { get; init; }
}
