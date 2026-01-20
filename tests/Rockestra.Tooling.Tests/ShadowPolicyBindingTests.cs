using System.Reflection;
using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class ShadowPolicyBindingTests
{
    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    private sealed class TestGuardrailsProvider : ISlotGuardrailsProvider
    {
        private readonly SlotGuardrails _guardrails;

        public TestGuardrailsProvider(SlotGuardrails guardrails)
        {
            ArgumentNullException.ThrowIfNull(guardrails);
            _guardrails = guardrails;
        }

        public SlotGuardrails? Get(string flowId, string slotId) => _guardrails;
    }

    [Fact]
    public void Compile_reports_unknown_shadow_fields_with_deterministic_json_path()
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
                        "policies": { "shadow": { "sample_rate": 10, "cap_ms": 10, "nope": true } }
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
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.nope"
            });
    }

    [Fact]
    public void Compile_reports_shadow_type_errors_with_deterministic_json_path()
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
                        "policies": { "shadow": { "sample_rate": "nope", "cap_ms": 10 } }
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
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.sample_rate"
            });
    }

    [Fact]
    public void Compile_binds_shadow_policy_to_call_policy()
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
                        "policies": { "shadow": { "sample_rate": 42, "timeout_ms": 12, "cap_ms": 10 } }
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

        Assert.False(result.HasErrors);
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var policy = GetFirstParallelCallPolicy<int, int>(plan, "f1", "cg");

        Assert.True(policy.Shadow.IsEnabled);
        Assert.Equal(42, policy.Shadow.SampleRate);
        Assert.Equal(12, policy.Shadow.TimeoutMs);
        Assert.Equal(10, policy.Shadow.CapMs);
        Assert.Equal(ShadowJoinMode.FlowEnd, policy.Shadow.Join);
    }

    [Fact]
    public void Compile_binds_shadow_hash_fields_to_call_policy()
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
                          "shadow": {
                            "sample_rate": 42,
                            "timeout_ms": 12,
                            "cap_ms": 10,
                            "hash_attr": "user_id",
                            "salt": "exp_a"
                          }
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
                blueprint: static _ => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.False(result.HasErrors);
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var policy = GetFirstParallelCallPolicy<int, int>(plan, "f1", "cg");

        Assert.True(policy.Shadow.IsEnabled);
        Assert.Equal(42, policy.Shadow.SampleRate);
        Assert.Equal(12, policy.Shadow.TimeoutMs);
        Assert.Equal(10, policy.Shadow.CapMs);
        Assert.Equal(ShadowJoinMode.FlowEnd, policy.Shadow.Join);
        Assert.Equal("user_id", policy.Shadow.HashAttr);
        Assert.Equal("exp_a", policy.Shadow.Salt);
        Assert.True(policy.Shadow.IsDeterministic);
    }

    [Fact]
    public void Compile_fails_when_shadow_hash_attr_is_set_without_salt()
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
                        "policies": { "shadow": { "sample_rate": 42, "cap_ms": 10, "hash_attr": "user_id" } }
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
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.salt"
            });
    }

    [Fact]
    public void Compile_fails_when_shadow_salt_is_set_without_hash_attr()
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
                        "policies": { "shadow": { "sample_rate": 42, "cap_ms": 10, "salt": "exp_a" } }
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
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.hash_attr"
            });
    }

    [Fact]
    public void Compile_fails_when_shadow_timeout_ms_exceeds_guardrails_hard_cap()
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
                        "policies": { "shadow": { "sample_rate": 100, "timeout_ms": 101, "cap_ms": 10 } }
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

        var provider = new TestGuardrailsProvider(new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxTimeoutMsHard = 100 },
        });

        var result = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4403",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.timeout_ms"
            });
    }

    [Fact]
    public void Compile_fails_when_shadow_join_is_invalid()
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
                        "policies": { "shadow": { "sample_rate": 100, "cap_ms": 10, "join": "nope" } }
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
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.join"
            });
    }

    [Fact]
    public void Compile_fails_when_shadow_cap_ms_is_missing()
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
                        "policies": { "shadow": { "sample_rate": 100 } }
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
                Code: "RK4010",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.cap_ms"
            });
    }

    [Fact]
    public void Compile_fails_when_shadow_cap_ms_exceeds_guardrails_hard_cap()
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
                        "policies": { "shadow": { "sample_rate": 100, "cap_ms": 101 } }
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

        var provider = new TestGuardrailsProvider(new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxTimeoutMsHard = 100 },
        });

        var result = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);

        Assert.True(result.HasErrors);
        Assert.Contains(
            result.Diagnostics,
            d => d is
            {
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4403",
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.shadow.cap_ms"
            });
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
