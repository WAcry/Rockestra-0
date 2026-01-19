using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class OverlaySelectorFailFastTests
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
    public void Validate_rejects_overlays_with_selector()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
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
          "overlays": [
            {
              "layer": "experiment",
              "overlay_id": "o1",
              "selector": { "env": "prod" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK1201", Path: "$.overlays[0].selector" });
    }

    [Fact]
    public void Compile_rejects_overlays_with_selector()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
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
          "overlays": [
            {
              "layer": "experiment",
              "overlay_id": "o1",
              "selector": { "env": "prod" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var result = PlanCompiler.Compile(bundle, registry, catalog, blueprintVersion: "bp");

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4008", Path: "$.overlays[0].selector" });
    }
}

