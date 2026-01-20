using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class HedgePolicyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

    private sealed class ImmediateOkModule : IModule<IdentityArgs, int, int>
    {
        public int Executions { get; private set; }

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input));
        }
    }

    private sealed class ControlledAsyncModule : IModule<IdentityArgs, int, int>
    {
        private readonly object _lock = new();
        private readonly List<TaskCompletionSource<Outcome<int>>> _tcs = new();
        private readonly List<CancellationToken> _tokens = new();
        private readonly List<(int TargetCount, TaskCompletionSource<bool> Tcs)> _executionWaiters = new();

        public int Executions
        {
            get
            {
                lock (_lock)
                {
                    return _tcs.Count;
                }
            }
        }

        public CancellationToken GetToken(int index)
        {
            lock (_lock)
            {
                return _tokens[index];
            }
        }

        public Task WaitForExecutionsAsync(int targetCount)
        {
            if (targetCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetCount), targetCount, "TargetCount must be > 0.");
            }

            lock (_lock)
            {
                if (_tcs.Count >= targetCount)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _executionWaiters.Add((targetCount, tcs));
                return tcs.Task;
            }
        }

        public void CompleteOk(int index, int value)
        {
            lock (_lock)
            {
                _tcs[index].TrySetResult(Outcome<int>.Ok(value));
            }
        }

        public void CompleteFail(int index, string code)
        {
            lock (_lock)
            {
                _tcs[index].TrySetResult(Outcome<int>.Fail(code));
            }
        }

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            var tcs = new TaskCompletionSource<Outcome<int>>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_lock)
            {
                _tcs.Add(tcs);
                _tokens.Add(ctx.CancellationToken);

                var count = _tcs.Count;
                for (var i = _executionWaiters.Count - 1; i >= 0; i--)
                {
                    if (count >= _executionWaiters[i].TargetCount)
                    {
                        _executionWaiters[i].Tcs.TrySetResult(true);
                        _executionWaiters.RemoveAt(i);
                    }
                }
            }

            _ = ctx.CancellationToken.Register(() => tcs.TrySetCanceled(ctx.CancellationToken));

            return new ValueTask<Outcome<int>>(tcs.Task);
        }
    }

    [Fact]
    public async Task ParallelSlot_starts_hedge_after_delay_when_first_attempt_is_in_flight()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "ctrl",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 1));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "ctrl", args: new IdentityArgs(), enabled: true, policy: policy)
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
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        var executeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1);

        time.Advance(TimeSpan.FromMilliseconds(99));
        await Task.Yield();
        Assert.Equal(1, module.Executions);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await module.WaitForExecutionsAsync(2);

        module.CompleteOk(index: 1, value: 123);

        var outcome = await executeTask;

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.True(outcome.Value[0].Outcome.IsOk);
        Assert.Equal(123, outcome.Value[0].Outcome.Value);
        Assert.True(module.GetToken(0).IsCancellationRequested);
    }

    [Fact]
    public async Task ParallelSlot_does_not_start_hedge_when_first_attempt_completes_before_delay()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ImmediateOkModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ImmediateOkModule, IdentityArgs, int, int>(
                moduleTypeId: "ok",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 1));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "ok", args: new IdentityArgs(), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(7);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.True(outcome.Value[0].Outcome.IsOk);
        Assert.Equal(7, outcome.Value[0].Outcome.Value);
        Assert.Equal(1, module.Executions);
    }

    [Fact]
    public async Task ParallelSlot_returns_first_ok_even_if_another_attempt_finishes_with_fail_first()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "ctrl",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 1));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "ctrl", args: new IdentityArgs(), enabled: true, policy: policy)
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
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        var executeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1);

        time.Advance(TimeSpan.FromMilliseconds(100));
        await module.WaitForExecutionsAsync(2);

        module.CompleteFail(index: 0, code: "nope");
        module.CompleteOk(index: 1, value: 999);

        var outcome = await executeTask;

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.True(outcome.Value[0].Outcome.IsOk);
        Assert.Equal(999, outcome.Value[0].Outcome.Value);
    }

    [Fact]
    public async Task ParallelSlot_does_not_launch_hedge_when_deadline_expires_before_delay()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "ctrl",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 1));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "ctrl", args: new IdentityArgs(), enabled: true, policy: policy)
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
            deadline: time.GetUtcNow().AddMilliseconds(50),
            timeProvider: time,
            slotPlans);

        var executeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1);

        time.Advance(TimeSpan.FromMilliseconds(50));

        var outcome = await executeTask;

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Timeout, outcome.Value[0].Outcome.Kind);
        Assert.Equal(1, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_starts_hedge_after_delay_and_returns_winner()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "ctrl",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 1));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe")
                    .Step<IdentityArgs, int>("s1", moduleTypeId: "ctrl", args: new IdentityArgs(), policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(7);

                    return outcome;
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1);

        time.Advance(TimeSpan.FromMilliseconds(100));
        await module.WaitForExecutionsAsync(2);

        module.CompleteOk(index: 1, value: 7);

        var outcome = await executeTask;

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(7, outcome.Value);
        Assert.True(module.GetToken(0).IsCancellationRequested);
    }
}
