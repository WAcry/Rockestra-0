using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class ArtifactValidationTests
{
    private sealed class NoopModule : IModule<int, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<int, int> ctx) => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Validate_reports_unknown_module_type_id()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<NoopModule, int, int, int>(
                moduleTypeId: "known",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new NoopModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "homefeed",
                declaredSlotIds: ["s1"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "homefeed": {
                "slots": {
                  "s1": {
                    "calls": [
                      { "call_id": "c1", "use": "missing", "enabled": true }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK2003" });
    }

    [Fact]
    public void Validate_reports_missing_call_id()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<NoopModule, int, int, int>(
                moduleTypeId: "known",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new NoopModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "homefeed",
                declaredSlotIds: ["s1"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "homefeed": {
                "slots": {
                  "s1": {
                    "calls": [
                      { "use": "known", "enabled": true }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK1001", Path: "$.base.flows.homefeed.slots.s1.calls[0].call_id" });
    }

    [Fact]
    public void Validate_reports_unknown_flow_id()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<NoopModule, int, int, int>(
                moduleTypeId: "known",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new NoopModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "homefeed",
                declaredSlotIds: ["s1"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "unknown_flow": {
                "slots": {
                  "s1": {
                    "calls": [
                      { "call_id": "c1", "use": "known", "enabled": true }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK2001" });
    }

    [Fact]
    public void Validate_reports_unknown_slot_id()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<NoopModule, int, int, int>(
                moduleTypeId: "known",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new NoopModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "homefeed",
                declaredSlotIds: ["s1"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "homefeed": {
                "slots": {
                  "s2": {
                    "calls": [
                      { "call_id": "c1", "use": "known", "enabled": true }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK2002" });
    }

    [Fact]
    public void Validate_reports_illegal_slot_shape()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<NoopModule, int, int, int>(
                moduleTypeId: "known",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new NoopModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "homefeed",
                declaredSlotIds: ["s1"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "homefeed": {
                "slots": {
                  "s1": {
                    "calls": [
                      { "call_id": "c1", "use": "known", "enabled": true }
                    ],
                    "steps": [
                      { "step_id": "s1", "use": "known", "enabled": true }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK1101" });
    }
}

