using DroidForge.Core.Enums;

namespace DroidForge.Core.Results;

/// <summary>
/// A categorized error with a user-friendly message and optional technical details for Advanced Mode.
/// </summary>
public sealed record ErrorInfo(ErrorCode Code, string Message, string? TechnicalDetails = null)
{
    public static ErrorInfo From(Exception exception, ErrorCode code = ErrorCode.Unexpected, string? message = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new ErrorInfo(code, message ?? exception.Message, exception.GetType().FullName + ": " + exception.Message);
    }

    public override string ToString() => $"{Code}: {Message}";
}
