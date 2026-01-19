using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class ArtifactValidationUnknownFieldTests
{
    private sealed class NoopModule : IModule<int, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<int, int> ctx) => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void Validate_reports_unknown_field_in_base_object()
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
            "unknown_base_field": 123,
            "flows": {
              "homefeed": {
                "slots": {
                  "s1": {
                    "calls": [
                      { "call_id": "c1", "use": "known", "enabled": true }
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
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK1002", Path: "$.base.unknown_base_field" });
    }

    [Fact]
    public void Validate_reports_unknown_field_in_call_override()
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
                "homefeed": {
                  "slots": {
                    "s1": {
                      "call_overrides": {
                        "c1": {
                          "enabled": false,
                          "unknown_override_field": true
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

        var result = ArtifactValidator.Validate(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: ArtifactDiagnosticSeverity.Error, Code: "RK1002", Path: "$.overlays[0].flows.homefeed.slots.s1.call_overrides.c1.unknown_override_field" });
    }
}

