using DroidForge.Core.Enums;
using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Provides the currently resolved tool information to infrastructure clients.</summary>
public interface IToolRegistry
{
    ToolInfo Get(ToolKind kind);

    /// <summary>Re-runs detection for all tools using the current settings.</summary>
    Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default);

    event EventHandler? ToolsChanged;
}
