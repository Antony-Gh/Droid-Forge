using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Locates and validates Android platform tools.</summary>
public interface IToolLocator
{
    /// <param name="kind">Tool to locate.</param>
    /// <param name="configuredPath">Optional user-configured path. When non-empty no other location is searched.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<ToolInfo> LocateAsync(ToolKind kind, string? configuredPath, CancellationToken cancellationToken = default);
}
