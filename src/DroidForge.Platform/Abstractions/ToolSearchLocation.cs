using DroidForge.Core.Enums;

namespace DroidForge.Platform.Abstractions;

/// <summary>A directory to search for a tool executable, with the reason it is searched.</summary>
public sealed record ToolSearchLocation(string Directory, ToolSource Source);
