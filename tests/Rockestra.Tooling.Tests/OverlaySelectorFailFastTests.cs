using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class OverlaySelectorTests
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
    public void Validate_accepts_supported_overlay_selectors()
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

        Assert.False(result.HasErrors);
    }

    [Fact]
    public async Task Compile_applies_overlays_only_when_selector_matches()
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
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return outcomes[0].Outcome;
                })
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
              "selector": { "experiment_layer": "exp1", "variant": "treatment" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "args": { "delta": 2 } }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var compile1 = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            blueprintVersion: "bp",
            selectorInput: new OverlaySelectorInput(
                Env: null,
                Variants: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["exp1"] = "treatment",
                },
                Attrs: null));

        Assert.False(compile1.HasErrors);
        var plan1 = compile1.Plan ?? throw new InvalidOperationException("Expected plan.");

        var compile2 = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            blueprintVersion: "bp",
            selectorInput: new OverlaySelectorInput(
                Env: null,
                Variants: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["exp1"] = "control",
                },
                Attrs: null));

        Assert.False(compile2.HasErrors);
        var plan2 = compile2.Plan ?? throw new InvalidOperationException("Expected plan.");

        Assert.NotEqual(plan1.Metadata.ArtifactHash, plan2.Metadata.ArtifactHash);
        Assert.NotEqual(plan1.Metadata.PlanId, plan2.Metadata.PlanId);

        var host = new FlowHost(registry, catalog);

        var outcome1 = await host.ExecuteAsync<int>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan1));

        var outcome2 = await host.ExecuteAsync<int>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan2));

        Assert.True(outcome1.IsOk);
        Assert.True(outcome2.IsOk);
        Assert.Equal(2, outcome1.Value);
        Assert.Equal(1, outcome2.Value);
    }

    [Fact]
    public void Compile_fails_when_selector_schema_is_invalid()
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
              "selector": { "variant": "treatment" },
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

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            blueprintVersion: "bp",
            selectorInput: new OverlaySelectorInput(
                Env: null,
                Variants: new Dictionary<string, string>(StringComparer.Ordinal),
                Attrs: null));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4008", Path: "$.overlays[0].selector.experiment_layer" });
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
