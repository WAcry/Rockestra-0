using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerGuardrailsTests
{
    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    private sealed class SingleSlotGuardrailsProvider(string flowId, string slotId, SlotGuardrails guardrails) : ISlotGuardrailsProvider
    {
        public SlotGuardrails? Get(string f, string s)
            => string.Equals(flowId, f, StringComparison.Ordinal) && string.Equals(slotId, s, StringComparison.Ordinal)
                ? guardrails
                : null;
    }

    [Fact]
    public void Compile_emits_diagnostics_when_slot_exceeds_max_calls_hard()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {} },
                      { "call_id": "c2", "use": "m1", "enabled": true, "args": {} }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 1 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4401", Path: "$.base.flows.f1.slots.cg.calls" });
    }

    [Fact]
    public void Compile_emits_diagnostics_when_slot_exceeds_max_concurrency_hard()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                    "max_concurrency": 3,
                    "calls": [
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {} }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxConcurrencyHard = 2 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4402", Path: "$.base.flows.f1.slots.cg.max_concurrency" });
    }

    [Fact]
    public void Compile_emits_diagnostics_when_call_timeout_exceeds_max_timeout_ms_hard()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {}, "policies": { "timeout_ms": 250 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxTimeoutMsHard = 100 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4403", Path: "$.base.flows.f1.slots.cg.calls[0].policies.timeout_ms" });
    }

    [Fact]
    public void Compile_emits_diagnostics_when_call_max_hedges_exceeds_max_hedges_hard()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {}, "policies": { "hedge": { "delay_ms": 10, "max_hedges": 1 } } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxHedgesHard = 0 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4405", Path: "$.base.flows.f1.slots.cg.calls[0].policies.hedge.max_hedges" });
    }

    [Fact]
    public void Compile_emits_diagnostics_when_call_retry_max_attempts_exceeds_max_retry_attempts_hard()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {}, "policies": { "retry": { "max_attempts": 2, "on": ["timeout"] } } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxRetryAttemptsHard = 1 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4406", Path: "$.base.flows.f1.slots.cg.calls[0].policies.retry.max_attempts" });
    }

    [Fact]
    public void Compile_emits_diagnostics_when_step_retry_max_attempts_exceeds_max_retry_attempts_hard()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["pipe"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "step_id": "s1", "use": "m1", "enabled": true, "args": {}, "policies": { "retry": { "max_attempts": 2, "on": ["timeout"] } } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Pipeline<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxRetryAttemptsHard = 1 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "pipe", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4406", Path: "$.base.flows.f1.slots.pipe.steps[0].policies.retry.max_attempts" });
    }

    [Fact]
    public void Compile_does_not_emit_diagnostics_when_call_retry_max_attempts_within_hard_cap()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {}, "policies": { "retry": { "max_attempts": 2, "on": ["timeout"] } } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxRetryAttemptsHard = 2 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.False(result.HasErrors);
        Assert.NotNull(result.Plan);
    }

    [Fact]
    public void Compile_emits_diagnostics_when_module_kind_is_not_allowed()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, IdentityArgs, int, int>(
                moduleTypeId: "m1",
                kind: "rank",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {} }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SelectionConstraints = new SelectionConstraints { AllowedKinds = ["cg"] },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Null(result.Plan);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK4404", Path: "$.base.flows.f1.slots.cg.calls[0].use" });
    }
}
