namespace Rockestra.Core;

public readonly struct PlanMetadata
{
    public PlanMetadata(
        string planId,
        string artifactHash,
        string blueprintVersion,
        string engineVersion,
        string? artifactId = null)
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
}

