using System.Diagnostics.CodeAnalysis;
using DroidForge.Core.Enums;

namespace DroidForge.Core.Results;

/// <summary>Outcome of an operation without a value.</summary>
public readonly record struct Result
{
    private Result(ErrorInfo? error) => Error = error;

    public ErrorInfo? Error { get; }

    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess => Error is null;

    public static Result Success() => new(null);

    public static Result Failure(ErrorInfo error) => new(error ?? throw new ArgumentNullException(nameof(error)));

    public static Result Failure(ErrorCode code, string message, string? technicalDetails = null) =>
        new(new ErrorInfo(code, message, technicalDetails));
}

/// <summary>Outcome of an operation that produces a value on success.</summary>
public readonly record struct Result<T>
{
    private readonly T? _value;

    private Result(T? value, ErrorInfo? error)
    {
        _value = value;
        Error = error;
    }

    public ErrorInfo? Error { get; }

    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess => Error is null;

    /// <summary>The value. Throws when the result is a failure, so failures can never be read as data.</summary>
    public T Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException($"Cannot read the value of a failed result ({Error}).");

    public static Result<T> Success(T value) => new(value, null);

    public static Result<T> Failure(ErrorInfo error) => new(default, error ?? throw new ArgumentNullException(nameof(error)));

    public static Result<T> Failure(ErrorCode code, string message, string? technicalDetails = null) =>
        new(default, new ErrorInfo(code, message, technicalDetails));

    public Result<TOut> Map<TOut>(Func<T, TOut> map) =>
        IsSuccess ? Result<TOut>.Success(map(_value!)) : Result<TOut>.Failure(Error);

    public Result ToResult() => IsSuccess ? Result.Success() : Result.Failure(Error);
}
