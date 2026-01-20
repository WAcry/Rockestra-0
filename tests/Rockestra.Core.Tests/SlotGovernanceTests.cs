namespace Rockestra.Core.Tests;

using Rockestra.Core.Testing;

public sealed class SlotGovernanceTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class AttributesServiceProvider(IFlowAttributes attrs) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IFlowAttributes) ? attrs : null;
    }

    private sealed class TestFlowAttributes(Dictionary<string, string> values) : IFlowAttributes
    {
        public bool TryGet(string key, out string value)
        {
            if (values.TryGetValue(key, out var v))
            {
                value = v;
                return true;
            }

            value = string.Empty;
            return false;
        }
    }

    private sealed record DelayArgs(int DelayMs);

    private sealed class DelayModule : IModule<DelayArgs, int, int>
    {
        public int Executions;

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<DelayArgs, int> ctx)
        {
            Executions++;
            await Task.Delay(ctx.Args.DelayMs, ctx.CancellationToken);
            return Outcome<int>.Ok(ctx.Input);
        }
    }

    private sealed record FailArgs(string Code);

    private sealed class FailModule : IModule<FailArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<FailArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Fail(ctx.Args.Code));
        }
    }

    private sealed record AddArgs(int Delta);

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
        }
    }

    private sealed record FallbackArgs(int Value);

    private sealed class FallbackModule : IModule<FallbackArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<FallbackArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Fallback(ctx.Args.Value));
        }
    }

    [Fact]
    public async Task ParallelSlot_skips_calls_when_gate_out()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
        });

        var gate = new GatePolicy(
            attrs: [new GateAttr("env", "staging")],
            rollout: GateRollout.Unset);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 1), enabled: true, policy: new CallPolicy(timeoutMs: 0, gate, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Skipped, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeCodes.GateOut, outcome.Value[0].Outcome.Code);
        Assert.Equal(0, mod.Executions);
    }

    [Fact]
    public async Task ParallelSlot_rejects_calls_when_bulkhead_is_full()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 1)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 50), enabled: true)
                    .Call("c2", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 50), enabled: true)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(2, outcome.Value.Length);
        Assert.True(outcome.Value[0].Outcome.IsOk || outcome.Value[1].Outcome.IsOk);
        Assert.True(
            outcome.Value[0].Outcome.Code == OutcomeCodes.BulkheadRejected ||
            outcome.Value[1].Outcome.Code == OutcomeCodes.BulkheadRejected);
    }

    [Fact]
    public async Task ParallelSlot_times_out_with_timeout_code_when_call_timeout_clamps_under_deadline()
    {
        var mod = new DelayModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 60_000), enabled: true, policy: new CallPolicy(timeoutMs: 5_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(30),
            timeProvider: time,
            slotPlans);

        var outcomeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();
        await Task.Yield();
        time.Advance(TimeSpan.FromSeconds(5));
        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Timeout, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeCodes.Timeout, outcome.Value[0].Outcome.Code);
    }

    [Fact]
    public async Task ParallelSlot_times_out_with_deadline_timeout_code_when_deadline_clamps_under_call_timeout()
    {
        var mod = new DelayModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 60_000), enabled: true, policy: new CallPolicy(timeoutMs: 10_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(5),
            timeProvider: time,
            slotPlans);

        var outcomeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();
        await Task.Yield();
        time.Advance(TimeSpan.FromSeconds(5));
        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Timeout, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeCodes.DeadlineTimeout, outcome.Value[0].Outcome.Code);
    }

    [Fact]
    public async Task PipelineSlot_passes_through_when_single_type_preserving_step_is_gated_out()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
        });

        var gate = new GatePolicy(
            attrs: [new GateAttr("env", "staging")],
            rollout: GateRollout.Unset);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 1), policy: new CallPolicy(timeoutMs: 0, gate, bulkhead: default, memo: default))
                    .Build())
            .Build();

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

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(0, outcome.Value);
        Assert.Equal(0, mod.Executions);
    }

    [Fact]
    public async Task PipelineSlot_continues_after_type_preserving_gate_out()
    {
        var gated = new DelayModule();
        var add = new AddModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: gated)
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add)
            .Build();

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
        });

        var gate = new GatePolicy(
            attrs: [new GateAttr("env", "staging")],
            rollout: GateRollout.Unset);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 1), policy: new CallPolicy(timeoutMs: 0, gate, bulkhead: default, memo: default))
                    .Step("s2", moduleTypeId: "add", args: new AddArgs(Delta: 7))
                    .Build())
            .Build();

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

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(7, outcome.Value);
        Assert.Equal(0, gated.Executions);
        Assert.Equal(1, add.Executions);
    }

    [Fact]
    public async Task PipelineSlot_preserves_fallback_when_type_preserving_step_is_gated_out()
    {
        var fallback = new FallbackModule();
        var gated = new AddModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FallbackModule, FallbackArgs, int, int>(
                moduleTypeId: "fallback",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: fallback)
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: gated)
            .Build();

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
        });

        var gate = new GatePolicy(
            attrs: [new GateAttr("env", "staging")],
            rollout: GateRollout.Unset);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "fallback", args: new FallbackArgs(Value: 123))
                    .Step("s2", moduleTypeId: "add", args: new AddArgs(Delta: 7), policy: new CallPolicy(timeoutMs: 0, gate, bulkhead: default, memo: default))
                    .Build())
            .Build();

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

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Fallback, outcome.Kind);
        Assert.Equal(123, outcome.Value);
        Assert.Equal(1, fallback.Executions);
        Assert.Equal(0, gated.Executions);
    }

    [Fact]
    public async Task PipelineSlot_times_out_with_timeout_code_when_call_timeout_clamps_under_deadline()
    {
        var mod = new DelayModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 60_000), policy: new CallPolicy(timeoutMs: 5_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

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

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(30),
            timeProvider: time,
            slotPlans);

        var outcomeTask = host.ExecuteAsync<int>("f1", flow).AsTask();
        await Task.Yield();
        time.Advance(TimeSpan.FromSeconds(5));
        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(OutcomeKind.Timeout, outcome.Kind);
        Assert.Equal(OutcomeCodes.Timeout, outcome.Code);
    }

    [Fact]
    public async Task PipelineSlot_times_out_with_deadline_timeout_code_when_deadline_clamps_under_call_timeout()
    {
        var mod = new DelayModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 60_000), policy: new CallPolicy(timeoutMs: 10_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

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

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(5),
            timeProvider: time,
            slotPlans);

        var outcomeTask = host.ExecuteAsync<int>("f1", flow).AsTask();
        await Task.Yield();
        time.Advance(TimeSpan.FromSeconds(5));
        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(OutcomeKind.Timeout, outcome.Kind);
        Assert.Equal(OutcomeCodes.DeadlineTimeout, outcome.Code);
    }

    [Fact]
    public async Task PipelineSlot_memo_is_request_scoped_and_reuses_non_ok_outcomes()
    {
        var mod = new FailModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FailModule, FailArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var memo = new MemoPolicy(key: "pipe_k1", singleflight: true);
        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: default, memo);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "fail", args: new FailArgs(Code: "nope"), policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["pipe"],
                async ctx =>
                {
                    var r1 = await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(0);

                    var r2 = await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(0);

                    return Outcome<int>.Ok(
                        (int)r1.Kind +
                        (int)r2.Kind);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal((int)OutcomeKind.Fail + (int)OutcomeKind.Fail, outcome.Value);
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task PipelineSlot_memo_singleflight_executes_once_when_concurrent_same_key()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var memo = new MemoPolicy(key: "k1", singleflight: true);
        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: default, memo);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p1", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 100), policy: policy)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p2", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 100), policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<OutcomeKind[]>(
                flowId: "f1",
                declaredSlotIds: ["p1", "p2"],
                async ctx =>
                {
                    var t1 = ctx.Slot("p1").Pipeline<int, int>().Invoke(0).AsTask();
                    var t2 = ctx.Slot("p2").Pipeline<int, int>().Invoke(0).AsTask();

                    var outcomes = await Task.WhenAll(t1, t2);
                    var r3 = await ctx.Slot("p1").Pipeline<int, int>().Invoke(0);

                    return Outcome<OutcomeKind[]>.Ok([outcomes[0].Kind, outcomes[1].Kind, r3.Kind]);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<OutcomeKind[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal([OutcomeKind.Ok, OutcomeKind.Ok, OutcomeKind.Ok], outcome.Value);
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task PipelineSlot_memo_singleflight_false_does_not_coalesce_but_reuses_completed_outcome()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var memo = new MemoPolicy(key: "k1", singleflight: false);
        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: default, memo);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p1", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 100), policy: policy)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p2", maxConcurrency: 0)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 100), policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<OutcomeKind[]>(
                flowId: "f1",
                declaredSlotIds: ["p1", "p2"],
                async ctx =>
                {
                    var t1 = ctx.Slot("p1").Pipeline<int, int>().Invoke(0).AsTask();
                    var t2 = ctx.Slot("p2").Pipeline<int, int>().Invoke(0).AsTask();

                    var outcomes = await Task.WhenAll(t1, t2);
                    var r3 = await ctx.Slot("p1").Pipeline<int, int>().Invoke(0);

                    return Outcome<OutcomeKind[]>.Ok([outcomes[0].Kind, outcomes[1].Kind, r3.Kind]);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<OutcomeKind[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal([OutcomeKind.Ok, OutcomeKind.Ok, OutcomeKind.Ok], outcome.Value);
        Assert.Equal(2, mod.Executions);
    }

    [Fact]
    public async Task PipelineSlot_is_rejected_when_shared_limit_key_bulkhead_is_full()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var shared = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: new BulkheadPolicy(limitKey: "shared"),
            memo: default);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "a", maxConcurrency: 1)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 200), enabled: true, policy: shared)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe", maxConcurrency: 1)
                    .Step("s1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 1), policy: shared)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                declaredSlotIds: ["a", "pipe"],
                async ctx =>
                {
                    var cg = ctx.Slot("a").Parallel<int, int>().Invoke(0).AsTask();
                    await Task.Delay(10);

                    var pipe = await ctx.Slot("pipe").Pipeline<int, int>().Invoke(0);

                    await cg;

                    return Outcome<string>.Ok($"{pipe.Kind}:{pipe.Code}");
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal("Rejected:bulkhead_rejected", outcome.Value);
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task Gate_rollout_is_deterministic_for_same_input()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["user_id"] = "user-123",
        });

        var gate = new GatePolicy(
            attrs: null,
            rollout: new GateRollout(percent: 50, hashAttr: "user_id", salt: "exp_a"));

        var policy = new CallPolicy(timeoutMs: 0, gate, bulkhead: default, memo: default);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 1), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<OutcomeKind>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<OutcomeKind>.Ok(outcomes[0].Outcome.Kind);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        OutcomeKind? first = null;
        for (var i = 0; i < 25; i++)
        {
            var outcome = await host.ExecuteAsync<OutcomeKind>("f1", flow);
            Assert.True(outcome.IsOk);

            first ??= outcome.Value;
            Assert.Equal(first.Value, outcome.Value);
        }
    }

    [Fact]
    public async Task ParallelSlot_memo_singleflight_reuses_outcome_and_executes_once()
    {
        var mod = new FailModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FailModule, FailArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var memo = new MemoPolicy(key: "k1", singleflight: true);
        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: default, memo);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "fail", args: new FailArgs(Code: "nope"), enabled: true, policy: policy)
                    .Call("c2", moduleTypeId: "fail", args: new FailArgs(Code: "nope"), enabled: true, policy: policy)
                    .Build())
            .Build();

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

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(2, outcome.Value.Length);
        Assert.Equal(OutcomeKind.Fail, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeKind.Fail, outcome.Value[1].Outcome.Kind);
        Assert.Equal("nope", outcome.Value[0].Outcome.Code);
        Assert.Equal("nope", outcome.Value[1].Outcome.Code);
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task ParallelSlot_memo_singleflight_false_does_not_coalesce_but_reuses_completed_outcome()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var memo = new MemoPolicy(key: "k1", singleflight: false);
        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: default, memo);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 100), enabled: true, policy: policy)
                    .Call("c2", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 100), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<OutcomeKind[]>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var r1 = await ctx.Slot("cg").Parallel<int, int>().Invoke(0);
                    var r2 = await ctx.Slot("cg").Parallel<int, int>().Invoke(0);

                    return Outcome<OutcomeKind[]>.Ok(
                    [
                        r1[0].Outcome.Kind,
                        r1[1].Outcome.Kind,
                        r2[0].Outcome.Kind,
                        r2[1].Outcome.Kind,
                    ]);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<OutcomeKind[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal([OutcomeKind.Ok, OutcomeKind.Ok, OutcomeKind.Ok, OutcomeKind.Ok], outcome.Value);
        Assert.Equal(2, mod.Executions);
    }

    [Fact]
    public async Task ParallelSlot_memo_is_request_scoped_across_multiple_slot_invocations()
    {
        var mod = new FailModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FailModule, FailArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var memo = new MemoPolicy(key: "k1", singleflight: true);
        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: default, memo);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "fail", args: new FailArgs(Code: "nope"), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var r1 = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    var r2 = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<int>.Ok(
                        (int)r1[0].Outcome.Kind +
                        (int)r2[0].Outcome.Kind);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal((int)OutcomeKind.Fail + (int)OutcomeKind.Fail, outcome.Value);
        Assert.Equal(1, mod.Executions);
    }

    [Fact]
    public async Task Bulkhead_limit_key_is_shared_across_slots_within_a_flow_execution()
    {
        var mod = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: mod)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: new BulkheadPolicy(limitKey: "shared"),
            memo: default);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "a", maxConcurrency: 1)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 50), enabled: true, policy: policy)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "b", maxConcurrency: 1)
                    .Call("c1", moduleTypeId: "delay", args: new DelayArgs(DelayMs: 50), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                declaredSlotIds: ["a", "b"],
                async ctx =>
                {
                    var t1 = ctx.Slot("a").Parallel<int, int>().Invoke(0).AsTask();
                    var t2 = ctx.Slot("b").Parallel<int, int>().Invoke(0).AsTask();

                    await Task.WhenAll(t1, t2);

                    var a = t1.Result[0].Outcome;
                    var b = t2.Result[0].Outcome;

                    return Outcome<string>.Ok($"{a.Kind}:{a.Code}|{b.Kind}:{b.Code}");
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Contains("Rejected:bulkhead_rejected", outcome.Value);
        Assert.Equal(1, mod.Executions);
    }
}
