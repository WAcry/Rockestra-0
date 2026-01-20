using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class M6EndToEndGovernanceTests
{
    private sealed class AttributesServiceProvider(IFlowAttributes attrs) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IFlowAttributes) ? attrs : null;
    }

    private sealed class TestFlowAttributes(Dictionary<string, string> values) : IFlowAttributes
    {
        public bool TryGet(string key, out string value) => values.TryGetValue(key, out value);
    }

    private sealed class SingleSlotGuardrailsProvider(string flowId, string slotId, SlotGuardrails guardrails) : ISlotGuardrailsProvider
    {
        public SlotGuardrails? Get(string f, string s)
            => string.Equals(flowId, f, StringComparison.Ordinal) && string.Equals(slotId, s, StringComparison.Ordinal)
                ? guardrails
                : null;
    }

    private sealed record DelayArgs
    {
        public int DelayMs { get; init; }
    }

    private sealed class DelayModule : IModule<DelayArgs, int, int>
    {
        public int Executions;

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<DelayArgs, int> ctx)
        {
            Executions++;
            if (ctx.Args.DelayMs > 0)
            {
                await Task.Delay(ctx.Args.DelayMs, ctx.CancellationToken);
            }

            return Outcome<int>.Ok(ctx.Input);
        }
    }

    private sealed record FailArgs
    {
        public string Code { get; init; } = string.Empty;
    }

    private sealed class FailModule : IModule<FailArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<FailArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Fail(ctx.Args.Code));
        }
    }

    [Fact]
    public async Task EndToEnd_bulkhead_reject_emits_bulkhead_rejected_code()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "default_timeout_ms": 1000,
                "slots": {
                  "cg": {
                    "max_concurrency": 1,
                    "calls": [
                      { "call_id": "c1", "use": "delay", "enabled": true, "args": { "delay_ms": 50 } },
                      { "call_id": "c2", "use": "delay", "enabled": true, "args": { "delay_ms": 50 } }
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
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 16, MaxConcurrencyHard = 16, MaxTimeoutMsHard = 5000 },
            SelectionConstraints = new SelectionConstraints { AllowedKinds = ["test"] },
        };

        var provider = new SingleSlotGuardrailsProvider("f1", "cg", guardrails);

        var validate = ArtifactValidator.Validate(bundle, registry, catalog, provider);
        Assert.False(validate.HasErrors);

        var compile = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);
        Assert.False(compile.HasErrors);

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans: compile.Plan!);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(2, outcome.Value.Length);
        Assert.Contains(outcome.Value, x => x.Outcome.Kind == OutcomeKind.Rejected && x.Outcome.Code == OutcomeCodes.BulkheadRejected);
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task EndToEnd_gate_out_is_pass_through_for_type_preserving_pipeline_step()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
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
                        "use": "delay",
                        "enabled": true,
                        "args": { "delay_ms": 1 },
                        "policies": { "gate": { "attrs": { "env": "prod" } } }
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
                async ctx =>
                {
                    return await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(0);
                })
            .Build();

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Pipeline<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 16, MaxConcurrencyHard = 16, MaxTimeoutMsHard = 5000 },
            SelectionConstraints = new SelectionConstraints { AllowedKinds = ["test"] },
        };

        var provider = new SingleSlotGuardrailsProvider("f1", "pipe", guardrails);

        var validate = ArtifactValidator.Validate(bundle, registry, catalog, provider);
        Assert.False(validate.HasErrors);

        var compile = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);
        Assert.False(compile.HasErrors);

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "staging",
        });

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans: compile.Plan!);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(0, outcome.Value);
        Assert.Equal(0, mod.Executions);
    }

    [Fact]
    public async Task EndToEnd_memo_singleflight_executes_once_and_reuses_outcome()
    {
        var mod = new FailModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FailModule, FailArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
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
                      { "call_id": "c1", "use": "fail", "enabled": true, "args": { "code": "nope" }, "policies": { "memo": { "key": "k1", "singleflight": true } } },
                      { "call_id": "c2", "use": "fail", "enabled": true, "args": { "code": "nope" }, "policies": { "memo": { "key": "k1", "singleflight": true } } }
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
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 16, MaxConcurrencyHard = 16, MaxTimeoutMsHard = 5000 },
            SelectionConstraints = new SelectionConstraints { AllowedKinds = ["test"] },
        };

        var provider = new SingleSlotGuardrailsProvider("f1", "cg", guardrails);

        var validate = ArtifactValidator.Validate(bundle, registry, catalog, provider);
        Assert.False(validate.HasErrors);

        var compile = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);
        Assert.False(compile.HasErrors);

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans: compile.Plan!);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(2, outcome.Value.Length);
        Assert.All(outcome.Value, x => Assert.Equal("nope", x.Outcome.Code));
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task EndToEnd_timeout_emits_timeout_code_when_call_timeout_clamps_under_deadline()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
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
                      { "call_id": "c1", "use": "delay", "enabled": true, "args": { "delay_ms": 200 }, "policies": { "timeout_ms": 30 } }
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
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 16, MaxConcurrencyHard = 16, MaxTimeoutMsHard = 5000 },
            SelectionConstraints = new SelectionConstraints { AllowedKinds = ["test"] },
        };

        var provider = new SingleSlotGuardrailsProvider("f1", "cg", guardrails);

        var compile = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);
        Assert.False(compile.HasErrors);

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans: compile.Plan!);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Timeout, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeCodes.Timeout, outcome.Value[0].Outcome.Code);
    }

    [Fact]
    public async Task EndToEnd_timeout_emits_deadline_timeout_code_when_deadline_clamps_under_call_timeout()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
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
                      { "call_id": "c1", "use": "delay", "enabled": true, "args": { "delay_ms": 200 }, "policies": { "timeout_ms": 1000 } }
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
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 16, MaxConcurrencyHard = 16, MaxTimeoutMsHard = 5000 },
            SelectionConstraints = new SelectionConstraints { AllowedKinds = ["test"] },
        };

        var provider = new SingleSlotGuardrailsProvider("f1", "cg", guardrails);

        var compile = PlanCompiler.Compile(bundle, registry, catalog, guardrailsProvider: provider);
        Assert.False(compile.HasErrors);

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddMilliseconds(100),
            timeProvider: TimeProvider.System,
            slotPlans: compile.Plan!);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Timeout, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeCodes.DeadlineTimeout, outcome.Value[0].Outcome.Code);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
