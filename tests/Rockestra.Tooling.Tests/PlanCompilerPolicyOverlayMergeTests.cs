using System.Reflection;
using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerPolicyOverlayMergeTests
{
    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Compile_deep_merges_call_override_policies_objects_preserving_sibling_fields_and_canonicalizes_output()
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
                          "timeout_ms": 10,
                          "gate": {
                            "attrs": { "z": "2", "a": "1" },
                            "rollout": { "percent": 42, "hash_attr": "user_id", "salt": "s1" }
                          }
                        }
                      }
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
                        "c1": {
                          "policies": {
                            "gate": { "rollout": { "percent": 5 } }
                          }
                        }
                      }
                    }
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
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var policy = GetFirstParallelCallPolicy<int, int>(plan, "f1", "cg");

        Assert.Equal(10, policy.TimeoutMs);

        var attrs = policy.Gate.Attrs.ToArray();
        Assert.Equal(2, attrs.Length);
        Assert.Equal("a", attrs[0].Key);
        Assert.Equal("1", attrs[0].Value);
        Assert.Equal("z", attrs[1].Key);
        Assert.Equal("2", attrs[1].Value);

        var rollout = policy.Gate.Rollout;
        Assert.True(rollout.IsEnabled);
        Assert.Equal(5, rollout.Percent);
        Assert.Equal("user_id", rollout.HashAttr);
        Assert.Equal("s1", rollout.Salt);
    }

    [Fact]
    public void Compile_stacks_multiple_overlays_when_merging_policies()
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
                          "timeout_ms": 10,
                          "gate": {
                            "attrs": { "z": "2", "a": "1" },
                            "rollout": { "percent": 42, "hash_attr": "user_id", "salt": "s1" }
                          }
                        }
                      }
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
                        "c1": {
                          "policies": { "gate": { "rollout": { "percent": 5 } } }
                        }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "emergency",
              "overlay_id": "o2",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "policies": { "timeout_ms": 20 } }
                      }
                    }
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
        var plan = result.Plan ?? throw new InvalidOperationException("Expected plan.");

        var policy = GetFirstParallelCallPolicy<int, int>(plan, "f1", "cg");

        Assert.Equal(20, policy.TimeoutMs);

        var attrs = policy.Gate.Attrs.ToArray();
        Assert.Equal(2, attrs.Length);
        Assert.Equal("a", attrs[0].Key);
        Assert.Equal("1", attrs[0].Value);
        Assert.Equal("z", attrs[1].Key);
        Assert.Equal("2", attrs[1].Value);

        var rollout = policy.Gate.Rollout;
        Assert.True(rollout.IsEnabled);
        Assert.Equal(5, rollout.Percent);
        Assert.Equal("user_id", rollout.HashAttr);
        Assert.Equal("s1", rollout.Salt);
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

