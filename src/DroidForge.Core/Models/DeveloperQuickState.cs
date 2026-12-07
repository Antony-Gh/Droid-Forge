namespace DroidForge.Core.Models;

public enum DeveloperAnimationScale
{
    Off = 0,
    Half = 1,
    Normal = 2,
}

/// <summary>Snapshot of allowlisted Android developer quick-toggle states and top window inspection metadata.</summary>
public sealed record DeveloperQuickState(
    bool? StayAwakeOnUsb = null,
    string? AnimationScaleDisplay = null,
    bool? ShowLayoutBounds = null,
    string? TopActivitySummary = null,
    string? DisplayGeometrySummary = null);
