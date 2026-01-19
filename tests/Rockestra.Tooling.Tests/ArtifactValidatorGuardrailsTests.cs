using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class ArtifactValidatorGuardrailsTests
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
    public void Validate_emits_diagnostics_when_slot_exceeds_max_calls_hard()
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

        var result = ArtifactValidator.Validate(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK2201", Path: "$.base.flows.f1.slots.cg.calls" });
    }

    [Fact]
    public void Validate_emits_diagnostics_when_slot_exceeds_max_concurrency_hard()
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

        var result = ArtifactValidator.Validate(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK2202", Path: "$.base.flows.f1.slots.cg.max_concurrency" });
    }

    [Fact]
    public void Validate_emits_diagnostics_when_call_timeout_exceeds_max_timeout_ms_hard()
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

        var result = ArtifactValidator.Validate(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK2203", Path: "$.base.flows.f1.slots.cg.calls[0].policies.timeout_ms" });
    }

    [Fact]
    public void Validate_emits_diagnostics_when_module_kind_is_not_allowed()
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

        var result = ArtifactValidator.Validate(
            bundle,
            registry,
            catalog,
            guardrailsProvider: new SingleSlotGuardrailsProvider("f1", "cg", guardrails));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Code: "RK2204", Path: "$.base.flows.f1.slots.cg.calls[0].use" });
    }
}

