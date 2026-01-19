using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerOverlayTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record DeepArgs
    {
        public int X { get; init; }
        public int Y { get; init; }
    }

    private sealed record NestedComplexArgs
    {
        public int A { get; init; }
        public DeepArgs Deep { get; init; } = new();
    }

    private sealed record ComplexArgs
    {
        public int Base { get; init; }
        public NestedComplexArgs Nested { get; init; } = new();
        public int[] Values { get; init; } = Array.Empty<int>();
    }

    private sealed class ComplexModule : IModule<ComplexArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<ComplexArgs, int> ctx)
        {
            var value = (ctx.Args.Base * 1000) + (ctx.Args.Nested.A * 100) + (ctx.Args.Nested.Deep.X * 10) + ctx.Args.Nested.Deep.Y + ctx.Args.Values[0];
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(value));
        }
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

    [Fact]
    public async Task Compile_applies_overlays_to_parallel_slot_preserving_base_order_and_appending_added_calls()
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
                      { "call_id": "c2", "use": "add_2", "enabled": true, "args": { "delta": 2 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "emergency",
              "overlay_id": "o1",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false },
                        "c3": { "use": "add_2", "enabled": true, "args": { "delta": 100 } },
                        "c0": { "use": "add_1", "enabled": true, "args": { "delta": 7 } }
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
        Assert.Equal(4, results.Length);
        Assert.Equal(["c1", "c2", "c0", "c3"], results.Select(static x => x.CallId).ToArray());

        Assert.Equal(OutcomeKind.Skipped, results[0].Outcome.Kind);
        Assert.Equal(12, results[1].Outcome.Value);
        Assert.Equal(17, results[2].Outcome.Value);
        Assert.Equal(110, results[3].Outcome.Value);

        Assert.Equal(1, add1.Executions);
        Assert.Equal(2, add2.Executions);
    }

    [Fact]
    public async Task Compile_deep_merges_call_override_args_objects_and_replaces_arrays()
    {
        var module = new ComplexModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ComplexModule, ComplexArgs, int, int>(
                moduleTypeId: "complex",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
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
                        "use": "complex",
                        "enabled": true,
                        "args": {
                          "base": 1,
                          "nested": { "a": 10, "deep": { "x": 2, "y": 3 } },
                          "values": [ 1, 2, 3 ]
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
                          "args": {
                            "nested": { "deep": { "y": 99 } },
                            "values": [ 9 ]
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
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var compile = PlanCompiler.Compile(bundle, registry, catalog);
        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan));

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal("c1", outcome.Value[0].CallId);
        Assert.Equal(OutcomeKind.Ok, outcome.Value[0].Outcome.Kind);
        Assert.Equal(2128, outcome.Value[0].Outcome.Value);
    }

    [Fact]
    public async Task Compile_deep_merges_step_override_args_objects_and_replaces_arrays()
    {
        var module = new ComplexModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ComplexModule, ComplexArgs, int, int>(
                moduleTypeId: "complex",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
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
                        "use": "complex",
                        "enabled": true,
                        "args": {
                          "base": 1,
                          "nested": { "a": 10, "deep": { "x": 2, "y": 3 } },
                          "values": [ 1, 2, 3 ]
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
                    "pipe": {
                      "step_overrides": {
                        "s1": {
                          "args": {
                            "nested": { "deep": { "y": 99 } },
                            "values": [ 9 ]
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
                declaredSlotIds: ["pipe"],
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(0);

                    return outcome;
                })
            .Build();

        var compile = PlanCompiler.Compile(bundle, registry, catalog);
        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        var outcome = await host.ExecuteAsync<int>("f1", new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan));

        Assert.True(outcome.IsOk);
        Assert.Equal(2128, outcome.Value);
    }

    [Fact]
    public async Task Compile_appends_added_calls_in_overlay_order_across_multiple_overlays()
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
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 1 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "qos",
              "priority": 10,
              "overlay_id": "o1",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c9": { "use": "add", "enabled": true, "args": { "delta": 9 } },
                        "c5": { "use": "add", "enabled": true, "args": { "delta": 5 } }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "qos",
              "priority": 20,
              "overlay_id": "o2",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c0": { "use": "add", "enabled": true, "args": { "delta": 0 } },
                        "c9": { "args": { "delta": 90 } }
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

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan));

        Assert.True(outcome.IsOk);
        var results = outcome.Value;
        Assert.Equal(4, results.Length);
        Assert.Equal(["c1", "c5", "c9", "c0"], results.Select(static x => x.CallId).ToArray());

        Assert.Equal(11, results[0].Outcome.Value);
        Assert.Equal(15, results[1].Outcome.Value);
        Assert.Equal(100, results[2].Outcome.Value);
        Assert.Equal(10, results[3].Outcome.Value);
    }

    [Fact]
    public async Task Compile_applies_overlays_to_pipeline_steps()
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
                      { "step_id": "add", "use": "add", "enabled": true, "args": { "delta": 1 } },
                      { "step_id": "to_string", "use": "to_string", "enabled": true, "args": { "prefix": "v=" } }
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
                    "pipe": {
                      "step_overrides": {
                        "add": { "args": { "delta": 10 } }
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
        Assert.Equal("v=51", outcome.Value);

        Assert.Equal(1, parse.Executions);
        Assert.Equal(1, add.Executions);
        Assert.Equal(1, toString.Executions);
    }

    [Fact]
    public void Compile_rejects_pipeline_overlays_that_add_new_steps()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ParseModule, ParseArgs, string, int>(
                moduleTypeId: "parse",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ParseModule())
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
                      { "step_id": "parse", "use": "parse", "enabled": true, "args": { "add": 0 } }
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
                    "pipe": {
                      "step_overrides": {
                        "missing_step": { "enabled": true }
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
                declaredSlotIds: ["pipe"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)))
            .Build();

        var result = PlanCompiler.Compile(bundle, registry, catalog);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d is { Severity: PlanDiagnosticSeverity.Error, Code: "RK4301" });
    }

    [Fact]
    public async Task Compile_applies_overlays_in_canonical_order_for_parallel_slots()
    {
        var add = new AddModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add)
            .Build();

        var jsonCanonical = """
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 1 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "qos",
              "priority": 10,
              "overlay_id": "disable_then_enable__1",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "qos",
              "priority": 20,
              "overlay_id": "disable_then_enable__2",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": true, "args": { "delta": 10 } }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """;

        var jsonReversed = """
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 1 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "qos",
              "priority": 20,
              "overlay_id": "disable_then_enable__2",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": true, "args": { "delta": 10 } }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "qos",
              "priority": 10,
              "overlay_id": "disable_then_enable__1",
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """;

        var bundle1 = ArtifactBundleJson.Parse(jsonCanonical);
        var bundle2 = ArtifactBundleJson.Parse(jsonReversed);

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(5);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var compile1 = PlanCompiler.Compile(bundle1, registry, catalog, blueprintVersion: "bp");
        Assert.False(compile1.HasErrors);
        var plan1 = compile1.Plan ?? throw new InvalidOperationException("Expected plan.");

        var compile2 = PlanCompiler.Compile(bundle2, registry, catalog, blueprintVersion: "bp");
        Assert.False(compile2.HasErrors);
        var plan2 = compile2.Plan ?? throw new InvalidOperationException("Expected plan.");

        Assert.Equal(plan1.Metadata.PlanId, plan2.Metadata.PlanId);

        var host = new FlowHost(registry, catalog);

        var outcome1 = await host.ExecuteAsync<CallOutcome<int>[]>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan1));

        var outcome2 = await host.ExecuteAsync<CallOutcome<int>[]>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan2));

        Assert.True(outcome1.IsOk);
        Assert.True(outcome2.IsOk);

        Assert.Single(outcome1.Value);
        Assert.Single(outcome2.Value);

        Assert.Equal("c1", outcome1.Value[0].CallId);
        Assert.Equal("c1", outcome2.Value[0].CallId);
        Assert.Equal(OutcomeKind.Ok, outcome1.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeKind.Ok, outcome2.Value[0].Outcome.Kind);
        Assert.Equal(15, outcome1.Value[0].Outcome.Value);
        Assert.Equal(15, outcome2.Value[0].Outcome.Value);

        Assert.Equal(2, add.Executions);
    }

    [Fact]
    public async Task Compile_applies_overlays_in_canonical_order_for_pipeline_slots()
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

        var jsonCanonical = """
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
                      { "step_id": "add", "use": "add", "enabled": true, "args": { "delta": 1 } },
                      { "step_id": "to_string", "use": "to_string", "enabled": true, "args": { "prefix": "v=" } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "experiment",
              "overlay_id": "experiment_then_emergency__1",
              "flows": {
                "f1": {
                  "slots": {
                    "pipe": {
                      "step_overrides": {
                        "add": { "args": { "delta": 10 } }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "emergency",
              "overlay_id": "experiment_then_emergency__2",
              "flows": {
                "f1": {
                  "slots": {
                    "pipe": {
                      "step_overrides": {
                        "add": { "args": { "delta": 100 } }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """;

        var jsonReversed = """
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
                      { "step_id": "add", "use": "add", "enabled": true, "args": { "delta": 1 } },
                      { "step_id": "to_string", "use": "to_string", "enabled": true, "args": { "prefix": "v=" } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "emergency",
              "overlay_id": "experiment_then_emergency__2",
              "flows": {
                "f1": {
                  "slots": {
                    "pipe": {
                      "step_overrides": {
                        "add": { "args": { "delta": 100 } }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "experiment",
              "overlay_id": "experiment_then_emergency__1",
              "flows": {
                "f1": {
                  "slots": {
                    "pipe": {
                      "step_overrides": {
                        "add": { "args": { "delta": 10 } }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """;

        var bundle1 = ArtifactBundleJson.Parse(jsonCanonical);
        var bundle2 = ArtifactBundleJson.Parse(jsonReversed);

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

        var compile1 = PlanCompiler.Compile(bundle1, registry, catalog, blueprintVersion: "bp");
        Assert.False(compile1.HasErrors);
        var plan1 = compile1.Plan ?? throw new InvalidOperationException("Expected plan.");

        var compile2 = PlanCompiler.Compile(bundle2, registry, catalog, blueprintVersion: "bp");
        Assert.False(compile2.HasErrors);
        var plan2 = compile2.Plan ?? throw new InvalidOperationException("Expected plan.");

        Assert.Equal(plan1.Metadata.PlanId, plan2.Metadata.PlanId);

        var host = new FlowHost(registry, catalog);

        var outcome1 = await host.ExecuteAsync<string>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan1));

        var outcome2 = await host.ExecuteAsync<string>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan2));

        Assert.True(outcome1.IsOk);
        Assert.True(outcome2.IsOk);
        Assert.Equal("v=141", outcome1.Value);
        Assert.Equal("v=141", outcome2.Value);

        Assert.Equal(2, parse.Executions);
        Assert.Equal(2, add.Executions);
        Assert.Equal(2, toString.Executions);
    }
}
