using System.Text.Json;
using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class OverlaySelectionEvidenceTests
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
    public async Task Compile_reports_overlay_match_and_exports_applied_overlays_in_exec_explain_json()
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
              "layer": "environment",
              "overlay_id": "o1",
              "priority": 0,
              "selector": { "env": "prod" },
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
            },
            {
              "layer": "environment",
              "overlay_id": "o2",
              "priority": 1,
              "selector": { "env": "prod" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "args": { "delta": 3 } }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "environment",
              "overlay_id": "o3",
              "priority": 2,
              "selector": { "env": "staging" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "args": { "delta": 4 } }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var compile = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            blueprintVersion: "bp",
            selectorInput: new OverlaySelectorInput(
                Env: "prod",
                Variants: null,
                Attrs: null));

        Assert.False(compile.HasErrors);

        var report = compile.OverlayMatchReport ?? throw new InvalidOperationException("Expected overlay match report.");

        Assert.Equal(3, report.Count);

        Assert.Equal("environment", report[0].Layer);
        Assert.Equal("o1", report[0].OverlayId);
        Assert.True(report[0].Matched);
        Assert.Equal("matched", report[0].Reason);

        Assert.Equal("environment", report[1].Layer);
        Assert.Equal("o2", report[1].OverlayId);
        Assert.True(report[1].Matched);
        Assert.Equal("matched", report[1].Reason);

        Assert.Equal("environment", report[2].Layer);
        Assert.Equal("o3", report[2].OverlayId);
        Assert.False(report[2].Matched);
        Assert.Equal("env_mismatch", report[2].Reason);

        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        Assert.Equal(2, plan.Metadata.AppliedOverlays.Count);
        Assert.Equal("environment", plan.Metadata.AppliedOverlays[0].Layer);
        Assert.Equal("o1", plan.Metadata.AppliedOverlays[0].OverlayId);
        Assert.False(string.IsNullOrEmpty(plan.Metadata.AppliedOverlays[0].OverlayHash));

        Assert.Equal("environment", plan.Metadata.AppliedOverlays[1].Layer);
        Assert.Equal("o2", plan.Metadata.AppliedOverlays[1].OverlayId);
        Assert.False(string.IsNullOrEmpty(plan.Metadata.AppliedOverlays[1].OverlayHash));

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan);

        flow.EnableExecExplain(ExplainLevel.Standard);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(3, outcome.Value);

        Assert.True(flow.TryGetExecExplain(out var explain));

        var json = ExecExplainJson.ExportJson(explain);
        using var doc = JsonDocument.Parse(json);

        var overlays = doc.RootElement.GetProperty("overlays");
        Assert.Equal(JsonValueKind.Array, overlays.ValueKind);
        Assert.Equal(2, overlays.GetArrayLength());

        Assert.Equal("environment", overlays[0].GetProperty("layer").GetString());
        Assert.Equal("o1", overlays[0].GetProperty("overlay_id").GetString());
        var hash1 = overlays[0].GetProperty("overlay_hash").GetString();
        Assert.False(string.IsNullOrEmpty(hash1));
        Assert.Equal(64, hash1!.Length);

        Assert.Equal("environment", overlays[1].GetProperty("layer").GetString());
        Assert.Equal("o2", overlays[1].GetProperty("overlay_id").GetString());
        var hash2 = overlays[1].GetProperty("overlay_hash").GetString();
        Assert.False(string.IsNullOrEmpty(hash2));
        Assert.Equal(64, hash2!.Length);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}

