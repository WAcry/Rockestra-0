using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class RetryPolicyBindingTests
{
    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Compile_fails_when_retry_max_attempts_gt_1_and_retry_on_is_missing_in_parallel_calls()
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
                        "policies": { "retry": { "max_attempts": 2 } }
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
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.retry.on"
            });
    }

    [Fact]
    public void Compile_fails_when_retry_is_enabled_for_at_most_once_module()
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
                        "policies": { "retry": { "max_attempts": 2, "on": ["fail"] } }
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
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.retry"
            });
    }

    [Fact]
    public void Compile_fails_when_retry_max_attempts_gt_1_and_retry_on_is_empty_in_pipeline_steps()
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
                        "policies": { "retry": { "max_attempts": 2, "on": [] } }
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
                Path: "$.base.flows.f1.slots.pipe.steps[0].policies.retry.on"
            });
    }

    [Fact]
    public void Compile_fails_when_retry_is_enabled_for_at_most_once_module_in_pipeline_steps()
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
                  "pipe": {
                    "steps": [
                      {
                        "step_id": "s1",
                        "use": "id",
                        "enabled": true,
                        "args": {},
                        "policies": { "retry": { "max_attempts": 2, "on": ["fail"] } }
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
                Path: "$.base.flows.f1.slots.pipe.steps[0].policies.retry"
            });
    }
}
