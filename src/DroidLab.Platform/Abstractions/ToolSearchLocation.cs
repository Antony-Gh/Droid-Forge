using DroidLab.Core.Enums;

namespace DroidLab.Platform.Abstractions;

/// <summary>A directory to search for a tool executable, with the reason it is searched.</summary>
public sealed record ToolSearchLocation(string Directory, ToolSource Source);
