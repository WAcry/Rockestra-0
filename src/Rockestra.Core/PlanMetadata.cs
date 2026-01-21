namespace Rockestra.Core;

public readonly struct PlanMetadata
{
    private readonly AppliedOverlay[]? _appliedOverlays;

    public PlanMetadata(
        string planId,
        string artifactHash,
        string blueprintVersion,
        string engineVersion,
        string? artifactId = null,
        IReadOnlyList<AppliedOverlay>? appliedOverlays = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(planId);
        ArgumentException.ThrowIfNullOrEmpty(artifactHash);
        ArgumentException.ThrowIfNullOrEmpty(blueprintVersion);
        ArgumentException.ThrowIfNullOrEmpty(engineVersion);

        PlanId = planId;
        ArtifactHash = artifactHash;
        BlueprintVersion = blueprintVersion;
        EngineVersion = engineVersion;
        ArtifactId = artifactId;

        _appliedOverlays = appliedOverlays switch
        {
            null => null,
            AppliedOverlay[] array => array.Length == 0 ? null : array,
            _ => appliedOverlays.Count == 0 ? null : CopyOverlays(appliedOverlays),
        };
    }

    public static PlanMetadata Empty { get; } = new(
        planId: "empty",
        artifactHash: "0",
        blueprintVersion: "unknown",
        engineVersion: "unknown",
        artifactId: null);

    public string PlanId { get; }

    public string ArtifactHash { get; }

    public string BlueprintVersion { get; }

    public string EngineVersion { get; }

    public string? ArtifactId { get; }

    public IReadOnlyList<AppliedOverlay> AppliedOverlays
        => _appliedOverlays ?? Array.Empty<AppliedOverlay>();

    private static AppliedOverlay[] CopyOverlays(IReadOnlyList<AppliedOverlay> source)
    {
        var copy = new AppliedOverlay[source.Count];

        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = source[i];
        }

        return copy;
    }
}

