using DroidForge.Core.Results;

namespace DroidForge.Core.Exceptions;

/// <summary>Exception carrying a categorized <see cref="ErrorInfo"/>. Used only where a Result cannot be returned.</summary>
public sealed class DroidForgeException : Exception
{
    public DroidForgeException(ErrorInfo error)
        : base(error?.Message)
    {
        Error = error ?? throw new ArgumentNullException(nameof(error));
    }

    public DroidForgeException(ErrorInfo error, Exception innerException)
        : base(error?.Message, innerException)
    {
        Error = error ?? throw new ArgumentNullException(nameof(error));
    }

    public ErrorInfo Error { get; }
}
