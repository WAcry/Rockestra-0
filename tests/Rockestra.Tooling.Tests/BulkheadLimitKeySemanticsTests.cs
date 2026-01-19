using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class BulkheadLimitKeySemanticsTests
{
    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Compile_fails_when_limit_key_is_set_but_slot_max_concurrency_is_missing_parallel()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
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
                      {
                        "call_id": "c1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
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
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4501",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.bulkhead.limit_key"
            });
    }

    [Fact]
    public void Compile_fails_when_limit_key_is_set_but_slot_max_concurrency_is_missing_pipeline()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "pipe": {
                    "steps": [
                      {
                        "step_id": "s1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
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
                declaredSlotIds: ["pipe"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4501",
                Path: "$.base.flows.f1.slots.pipe.steps[0].policies.bulkhead.limit_key"
            });
    }

    [Fact]
    public void Compile_fails_when_overlay_clears_pipeline_slot_max_concurrency_for_limit_key()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "pipe": {
                    "max_concurrency": 1,
                    "steps": [
                      {
                        "step_id": "s1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "emergency",
              "overlay_id": "o1",
              "flows": {
                "f1": {
                  "slots": {
                    "pipe": { "max_concurrency": 0 }
                  }
                }
              }
            }
          ]
        }
        """);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["pipe"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4501",
                Path: "$.base.flows.f1.slots.pipe.steps[0].policies.bulkhead.limit_key"
            });
    }

    [Fact]
    public void Compile_fails_when_limit_key_is_used_in_multiple_slots_with_conflicting_max_concurrency()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "a": {
                    "max_concurrency": 2,
                    "calls": [
                      {
                        "call_id": "c1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
                    ]
                  },
                  "b": {
                    "max_concurrency": 3,
                    "calls": [
                      {
                        "call_id": "c1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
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
                declaredSlotIds: ["a", "b"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4502",
                Path: "$.base.flows.f1.slots.b.calls[0].policies.bulkhead.limit_key"
            } && d.Message.Contains("k1", StringComparison.Ordinal) && d.Message.Contains("a", StringComparison.Ordinal) && d.Message.Contains("b", StringComparison.Ordinal));
    }

    [Fact]
    public void Compile_fails_when_overlay_introduces_conflicting_max_concurrency_for_shared_limit_key()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "a": {
                    "max_concurrency": 2,
                    "calls": [
                      {
                        "call_id": "c1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
                    ]
                  },
                  "b": {
                    "max_concurrency": 2,
                    "calls": [
                      {
                        "call_id": "c1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "emergency",
              "overlay_id": "o1",
              "flows": {
                "f1": {
                  "slots": {
                    "b": { "max_concurrency": 3 }
                  }
                }
              }
            }
          ]
        }
        """);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["a", "b"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4502",
                Path: "$.base.flows.f1.slots.b.calls[0].policies.bulkhead.limit_key"
            });
    }

    [Fact]
    public void Compile_allows_overlay_to_set_slot_max_concurrency_for_limit_key()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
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
                      {
                        "call_id": "c1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "bulkhead": { "limit_key": "k1" } }
                      }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "emergency",
              "overlay_id": "o1",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": { "max_concurrency": 1 }
                  }
                }
              }
            }
          ]
        }
        """);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.False(result.HasErrors);
        Assert.NotNull(result.Plan);
    }
}
