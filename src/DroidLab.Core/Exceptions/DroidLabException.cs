using DroidLab.Core.Results;

namespace DroidLab.Core.Exceptions;

/// <summary>Exception carrying a categorized <see cref="ErrorInfo"/>. Used only where a Result cannot be returned.</summary>
public sealed class DroidLabException : Exception
{
    public DroidLabException(ErrorInfo error)
        : base(error?.Message)
    {
        Error = error ?? throw new ArgumentNullException(nameof(error));
    }

    public DroidLabException(ErrorInfo error, Exception innerException)
        : base(error?.Message, innerException)
    {
        Error = error ?? throw new ArgumentNullException(nameof(error));
    }

    public ErrorInfo Error { get; }
}
