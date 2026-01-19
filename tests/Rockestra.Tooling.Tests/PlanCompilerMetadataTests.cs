using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerMetadataTests
{
    private sealed record AddArgs
    {
        public int Delta { get; init; }
    }

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    [Fact]
    public void Compile_sets_artifact_hash_deterministically_and_changes_on_semantic_change()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var json1 = """
        {
          "base": {
            "artifact_id": "a1",
            "format_version": 1,
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "use": "add", "args": { "delta": 1 }, "enabled": true, "call_id": "c1" }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """;

        var json2 = """
        { "overlays": [], "base": { "format_version": 1, "artifact_id": "a1", "flows": { "f1": { "slots": { "cg": { "calls": [ { "call_id": "c1", "enabled": true, "args": { "delta": 1 }, "use": "add" } ] } } } } } }
        """;

        var bundle1 = ArtifactBundleJson.Parse(json1);
        var bundle2 = ArtifactBundleJson.Parse(json2);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var compile1 = PlanCompiler.Compile(bundle1, registry, catalog, blueprintVersion: "bp1");
        Assert.False(compile1.HasErrors);
        var plan1 = compile1.Plan ?? throw new InvalidOperationException("Expected plan.");

        var compile2 = PlanCompiler.Compile(bundle2, registry, catalog, blueprintVersion: "bp1");
        Assert.False(compile2.HasErrors);
        var plan2 = compile2.Plan ?? throw new InvalidOperationException("Expected plan.");

        Assert.Equal(plan1.Metadata.ArtifactHash, plan2.Metadata.ArtifactHash);
        Assert.Equal(plan1.Metadata.PlanId, plan2.Metadata.PlanId);
        Assert.Equal("bp1", plan1.Metadata.BlueprintVersion);
        Assert.Equal("bp1", plan2.Metadata.BlueprintVersion);

        var changed = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 2 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var compile3 = PlanCompiler.Compile(changed, registry, catalog, blueprintVersion: "bp1");
        Assert.False(compile3.HasErrors);
        var plan3 = compile3.Plan ?? throw new InvalidOperationException("Expected plan.");

        Assert.NotEqual(plan1.Metadata.ArtifactHash, plan3.Metadata.ArtifactHash);
        Assert.NotEqual(plan1.Metadata.PlanId, plan3.Metadata.PlanId);
    }

    [Fact]
    public void PlanManager_preserves_plan_metadata_on_activation()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var bundle1 = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 1 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var bundle2 = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a2",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 2 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var plan1 = PlanCompiler.Compile(bundle1, registry, catalog, blueprintVersion: "bp1").Plan!;
        var plan2 = PlanCompiler.Compile(bundle2, registry, catalog, blueprintVersion: "bp2").Plan!;

        var plans = new PlanManager(plan1);

        Assert.Equal(plan1.Metadata.PlanId, plans.Active.Metadata.PlanId);
        Assert.Equal(plan1.Metadata.ArtifactHash, plans.Active.Metadata.ArtifactHash);
        Assert.Equal(plan1.Metadata.BlueprintVersion, plans.Active.Metadata.BlueprintVersion);

        plans.Activate(plan2);

        Assert.Equal(plan2.Metadata.PlanId, plans.Active.Metadata.PlanId);
        Assert.Equal(plan2.Metadata.ArtifactHash, plans.Active.Metadata.ArtifactHash);
        Assert.Equal(plan2.Metadata.BlueprintVersion, plans.Active.Metadata.BlueprintVersion);
    }
}
