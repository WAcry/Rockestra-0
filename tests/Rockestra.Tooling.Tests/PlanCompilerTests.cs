using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record AddArgs
    {
        public int Delta { get; init; }
    }

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
        }
    }

    private sealed record ParseArgs
    {
        public int Add { get; init; }
    }

    private sealed class ParseModule : IModule<ParseArgs, string, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<ParseArgs, string> ctx)
        {
            Executions++;
            return int.TryParse(ctx.Input, out var value)
                ? new ValueTask<Outcome<int>>(Outcome<int>.Ok(value + ctx.Args.Add))
                : new ValueTask<Outcome<int>>(Outcome<int>.Fail("bad_input"));
        }
    }

    private sealed record ToStringArgs
    {
        public string Prefix { get; init; } = string.Empty;
    }

    private sealed class ToStringModule : IModule<ToStringArgs, int, string>
    {
        public int Executions;

        public ValueTask<Outcome<string>> ExecuteAsync(ModuleContext<ToStringArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<string>>(Outcome<string>.Ok(ctx.Args.Prefix + ctx.Input));
        }
    }

    private sealed record IdentityArgs;

    private sealed class IdentityStringModule : IModule<IdentityArgs, string, string>
    {
        public ValueTask<Outcome<string>> ExecuteAsync(ModuleContext<IdentityArgs, string> ctx)
            => new(Outcome<string>.Ok(ctx.Input));
    }

    [Fact]
    public async Task Compile_builds_executable_parallel_slot_plan_and_binds_args()
    {
        var add1 = new AddModule();
        var add2 = new AddModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add_1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add1)
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add_2",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add2)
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
                      { "call_id": "c1", "use": "add_1", "enabled": true, "args": { "delta": 1 } },
                      { "call_id": "c2", "use": "add_2", "enabled": false, "args": { "delta": 100 } },
                      { "call_id": "c3", "use": "add_2", "enabled": true, "args": { "delta": 2 } }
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
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(10);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var compile = PlanCompiler.Compile(bundle, registry, catalog);
        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);

        var results = outcome.Value;
        Assert.Equal(3, results.Length);

        Assert.Equal("c1", results[0].CallId);
        Assert.Equal("add_1", results[0].ModuleTypeId);
        Assert.True(results[0].Outcome.IsOk);
        Assert.Equal(11, results[0].Outcome.Value);

        Assert.Equal("c2", results[1].CallId);
        Assert.Equal("add_2", results[1].ModuleTypeId);
        Assert.Equal(OutcomeKind.Skipped, results[1].Outcome.Kind);
        Assert.Equal(OutcomeCodes.Disabled, results[1].Outcome.Code);

        Assert.Equal("c3", results[2].CallId);
        Assert.Equal("add_2", results[2].ModuleTypeId);
        Assert.True(results[2].Outcome.IsOk);
        Assert.Equal(12, results[2].Outcome.Value);

        Assert.Equal(1, add1.Executions);
        Assert.Equal(1, add2.Executions);
    }

    [Fact]
    public async Task Compile_builds_executable_pipeline_slot_plan_and_binds_args()
    {
        var parse = new ParseModule();
        var add = new AddModule();
        var toString = new ToStringModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ParseModule, ParseArgs, string, int>(
                moduleTypeId: "parse",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: parse)
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add)
            .AddSingleton<ToStringModule, ToStringArgs, int, string>(
                moduleTypeId: "to_string",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: toString)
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
                      { "step_id": "parse", "use": "parse", "enabled": true, "args": { "add": 0 } },
                      { "step_id": "add", "use": "add", "enabled": false, "args": { "delta": 1 } },
                      { "step_id": "to_string", "use": "to_string", "enabled": true, "args": { "prefix": "v=" } }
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
            .Flow<string>(
                flowId: "f1",
                declaredSlotIds: ["pipe"],
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<string, string>()
                        .Invoke("41");

                    return outcome;
                })
            .Build();

        var compile = PlanCompiler.Compile(bundle, registry, catalog);
        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan);

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal("v=41", outcome.Value);

        Assert.Equal(1, parse.Executions);
        Assert.Equal(0, add.Executions);
        Assert.Equal(1, toString.Executions);
    }

    [Fact]
    public void Compile_reports_parallel_signature_mismatch()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .AddSingleton<IdentityStringModule, IdentityArgs, string, string>(
                moduleTypeId: "id_str",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityStringModule())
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
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 1 } },
                      { "call_id": "c2", "use": "id_str", "enabled": true, "args": { } }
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
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4101" });
    }

    [Fact]
    public void Compile_reports_pipeline_break()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ParseModule, ParseArgs, string, int>(
                moduleTypeId: "parse",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ParseModule())
            .AddSingleton<IdentityStringModule, IdentityArgs, string, string>(
                moduleTypeId: "id_str",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new IdentityStringModule())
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
                      { "step_id": "parse", "use": "parse", "enabled": true, "args": { "add": 0 } },
                      { "step_id": "id_str", "use": "id_str", "enabled": true, "args": { } }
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
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4201" });
    }

    [Fact]
    public void Compile_reports_args_deserialization_failure()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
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
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": "nope" } }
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
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4001" });
    }

    [Fact]
    public async Task Compile_defaults_enabled_to_true_when_missing()
    {
        var add = new AddModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add)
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
                      { "call_id": "c1", "use": "add", "args": { "delta": 1 } }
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
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(10);

                    return outcomes[0].Outcome;
                })
            .Build();

        var compile = PlanCompiler.Compile(bundle, registry, catalog);
        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(11, outcome.Value);
        Assert.Equal(1, add.Executions);
    }

    [Fact]
    public void Compile_reports_missing_call_id_without_throwing()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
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
                      { "use": "add", "enabled": true, "args": { "delta": 1 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        PlanCompilationResult? result = null;

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var ex = Record.Exception(() => result = PlanCompiler.Compile(bundle, registry, catalog));
        Assert.Null(ex);

        Assert.NotNull(result);
        Assert.True(result!.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4003" });
    }
}
