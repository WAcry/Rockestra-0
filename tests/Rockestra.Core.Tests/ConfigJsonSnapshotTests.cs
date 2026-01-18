using Rockestra.ConfigDsl;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ConfigJsonSnapshotTests
{
    private sealed record ExampleArtifact(string FlowName, int MaxConcurrency, string[] Modules);

    [Fact]
    public void Serialize_is_stable_snapshot()
    {
        var artifact = new ExampleArtifact(
            FlowName: "GetRecommendations",
            MaxConcurrency: 16,
            Modules: ["features", "retrieval", "ranking"]);

        var json = ConfigJson.Serialize(artifact);
        GoldenFile.AssertEqual(json, "Snapshots/ConfigJsonSnapshotTests.ExampleArtifact.golden.json");
    }
}
