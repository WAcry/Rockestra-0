using System.Text.Json;

namespace Rockestra.Tooling;

internal readonly record struct ArtifactUnknownField(string Path, string Name);

public sealed record ArtifactBundle(
    ArtifactBase? Base,
    IReadOnlyList<ArtifactOverlay>? Overlays)
{
    internal IReadOnlyList<ArtifactUnknownField> UnknownFields { get; init; } = Array.Empty<ArtifactUnknownField>();
}

public sealed record ArtifactBase(
    int? FormatVersion,
    string? ArtifactId,
    IReadOnlyDictionary<string, ArtifactFlow>? Flows);

public sealed record ArtifactFlow(
    int? DefaultTimeoutMs,
    IReadOnlyDictionary<string, ArtifactSlot>? Slots);

public sealed record ArtifactSlot(
    int? MaxConcurrency,
    int? DefaultTimeoutMs,
    IReadOnlyList<ArtifactCall>? Calls,
    IReadOnlyList<ArtifactStep>? Steps);

public sealed record ArtifactCall(
    string? CallId,
    string? Use,
    bool? Enabled,
    JsonElement? Args,
    JsonElement? Policies);

public sealed record ArtifactStep(
    string? StepId,
    string? Use,
    bool? Enabled,
    JsonElement? Args,
    JsonElement? Policies);

public sealed record ArtifactOverlay(
    string? Layer,
    string? OverlayId,
    JsonElement? Selector,
    int? Priority,
    int? TtlSeconds,
    string? Operator,
    string? Reason,
    IReadOnlyDictionary<string, ArtifactOverlayFlow>? Flows);

public sealed record ArtifactOverlayFlow(
    IReadOnlyDictionary<string, ArtifactOverlaySlot>? Slots);

public sealed record ArtifactOverlaySlot(
    int? MaxConcurrency,
    int? DefaultTimeoutMs,
    IReadOnlyDictionary<string, ArtifactCallOverride>? CallOverrides,
    IReadOnlyDictionary<string, ArtifactStepOverride>? StepOverrides);

public sealed record ArtifactCallOverride(
    string? Use,
    bool? Enabled,
    JsonElement? Args,
    JsonElement? Policies);

public sealed record ArtifactStepOverride(
    string? Use,
    bool? Enabled,
    JsonElement? Args,
    JsonElement? Policies);
