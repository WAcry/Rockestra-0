using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PolicyBindingTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

    private sealed class IdentityModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Compile_reports_unknown_policy_fields_with_deterministic_json_path()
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
                        "policies": { "timeout_ms": 10, "nope": true }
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
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.nope"
            });
    }

    [Fact]
    public void Compile_reports_policy_type_errors_with_deterministic_json_path()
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
                        "policies": { "timeout_ms": "nope" }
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
                Path: "$.base.flows.f1.slots.cg.calls[0].policies.timeout_ms"
            });
    }
}

