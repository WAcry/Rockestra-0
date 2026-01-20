using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class HedgePolicyBindingTests
{
    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Compile_fails_when_hedge_max_hedges_is_zero_in_parallel_calls()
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
                        "policies": { "hedge": { "delay_ms": 10, "max_hedges": 0 } }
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
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.hedge.max_hedges"
            });
    }

    [Fact]
    public void Compile_fails_when_hedge_delay_ms_is_negative_in_pipeline_steps()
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
                        "policies": { "hedge": { "delay_ms": -1, "max_hedges": 1 } }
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
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.pipe.steps[0].policies.hedge.delay_ms"
            });
    }

    [Fact]
    public void Compile_fails_when_hedge_has_unknown_field()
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
                        "policies": { "hedge": { "delay_ms": 10, "max_hedges": 1, "oops": 1 } }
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
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.hedge.oops"
            });
    }

    [Fact]
    public void Compile_fails_when_hedge_is_enabled_for_at_most_once_module()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.AtMostOnce,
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
                        "policies": { "hedge": { "delay_ms": 10, "max_hedges": 1 } }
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
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.hedge"
            });
    }

    [Fact]
    public void Compile_succeeds_when_retry_and_hedge_are_both_enabled_for_call()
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
                        "policies": {
                          "retry": { "max_attempts": 2, "on": ["fail"] },
                          "hedge": { "delay_ms": 10, "max_hedges": 1 }
                        }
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
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.False(result.HasErrors);
        Assert.NotNull(result.Plan);
    }

    [Fact]
    public void Compile_succeeds_when_retry_and_hedge_are_both_enabled_for_step()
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
                        "policies": {
                          "retry": { "max_attempts": 2, "on": ["fail"] },
                          "hedge": { "delay_ms": 10, "max_hedges": 1 }
                        }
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
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.False(result.HasErrors);
        Assert.NotNull(result.Plan);
    }
}
