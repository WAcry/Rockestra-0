namespace Rockestra.Core;

public readonly record struct AppliedOverlay(
    string Layer,
    string OverlayId,
    string? OverlayHash = null);

