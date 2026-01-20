using System.Reflection;
using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerTimeoutHardCapInjectionTests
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
    public void Compile_injects_max_timeout_ms_hard_when_call_timeout_is_unset()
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
            SafetyBudgets = new SafetyBudgets { MaxTimeoutMsHard = 100 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.False(result.HasErrors);
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var policy = GetFirstParallelCallPolicy<int, int>(plan, "f1", "cg");
        Assert.Equal(100, policy.TimeoutMs);
    }

    [Fact]
    public void Compile_injects_max_timeout_ms_hard_when_step_timeout_is_unset()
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
                      { "step_id": "s1", "use": "m1", "enabled": true, "args": {} }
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
            SafetyBudgets = new SafetyBudgets { MaxTimeoutMsHard = 100 },
        };

        var result = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "pipe", guardrails));

        Assert.False(result.HasErrors);
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var slot = plan.Get("f1", "pipe");
        var typed = Assert.IsType<PipelineSlotPlan<int, int>>(slot);
        Assert.Equal(100, typed.Steps[0].Policy.TimeoutMs);
    }

    [Fact]
    public void Compile_injects_max_timeout_ms_hard_when_overlay_unsets_timeout_ms()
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
                      { "call_id": "c1", "use": "m1", "enabled": true, "args": {}, "policies": { "timeout_ms": 10 } }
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
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "policies": { "timeout_ms": null } }
                      }
                    }
                  }
                }
              }
            }
          ]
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

        Assert.False(result.HasErrors);
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var policy = GetFirstParallelCallPolicy<int, int>(plan, "f1", "cg");
        Assert.Equal(100, policy.TimeoutMs);
    }

    private static CallPolicy GetFirstParallelCallPolicy<TIn, TOut>(PlanInstance plan, string flowId, string slotId)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var slot = plan.Get(flowId, slotId);
        var typed = Assert.IsType<ParallelSlotPlan<TIn, TOut>>(slot);

        var callsField = typeof(ParallelSlotPlan<TIn, TOut>).GetField("_calls", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(callsField);

        var callsObject = callsField!.GetValue(typed);
        Assert.NotNull(callsObject);

        var calls = Assert.IsAssignableFrom<Array>(callsObject);
        Assert.True(calls.Length > 0);

        var call0 = calls.GetValue(0);
        Assert.NotNull(call0);

        var policyProperty = call0!.GetType().GetProperty("Policy", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(policyProperty);

        var policyObject = policyProperty!.GetValue(call0);
        Assert.NotNull(policyObject);

        return (CallPolicy)policyObject!;
    }
}

