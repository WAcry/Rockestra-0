using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class CancellationSemanticsTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record NoArgs;

    private sealed class SelfCanceledModule : IModule<NoArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
            => new(Task.FromCanceled<Outcome<int>>(new CancellationToken(canceled: true)));
    }

    private sealed class ThrowIfCanceledModule : IModule<NoArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input));
        }
    }

    private sealed class HangUntilCanceledModule : IModule<NoArgs, int, int>
    {
        private CancellationToken _token;

        public bool WaitForCancellation(TimeSpan timeout)
        {
            var token = _token;
            if (!token.CanBeCanceled)
            {
                return false;
            }

            return SpinWait.SpinUntil(() => token.IsCancellationRequested, timeout);
        }

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
        {
            _token = ctx.CancellationToken;

            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            return Outcome<int>.Ok(ctx.Input);
        }
    }

    private sealed class DelayAfterCancellationModule : IModule<NoArgs, int, int>
    {
        private readonly TimeSpan _postCancelDelay;
        private readonly TaskCompletionSource _cancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DelayAfterCancellationModule(TimeSpan postCancelDelay) => _postCancelDelay = postCancelDelay;

        public Task CancellationObserved => _cancellationObserved.Task;

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken);
            }
            catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
            {
                _cancellationObserved.TrySetResult();

                await Task.Delay(_postCancelDelay, ctx.TimeProvider, CancellationToken.None);
                ctx.CancellationToken.ThrowIfCancellationRequested();
            }

            return Outcome<int>.Ok(ctx.Input);
        }
    }

    private sealed class HedgeLoserIgnoresCancellationModule : IModule<NoArgs, int, int>
    {
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Outcome<int>> _firstCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executions;

        public Task FirstStarted => _firstStarted.Task;

        public Task SecondStarted => _secondStarted.Task;

        public void CompleteFirst(Outcome<int> outcome) => _firstCompletion.TrySetResult(outcome);

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
        {
            var attempt = Interlocked.Increment(ref _executions);
            if (attempt == 1)
            {
                _firstStarted.TrySetResult();
                return new ValueTask<Outcome<int>>(_firstCompletion.Task);
            }

            _secondStarted.TrySetResult();
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(123));
        }
    }

    [Fact]
    public async Task ParallelSlot_maps_module_thrown_OCE_to_fail_when_engine_token_not_canceled()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<SelfCanceledModule, NoArgs, int, int>(
                moduleTypeId: "oce",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new SelfCanceledModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "oce", args: new NoArgs())
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                static async ctx =>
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
        Assert.Equal(OutcomeKind.Fail, outcome.Value[0].Outcome.Kind);
        Assert.Equal("E_UNEXPECTED_CANCELLATION", outcome.Value[0].Outcome.Code);
    }

    [Fact]
    public async Task PipelineSlot_maps_module_thrown_OCE_to_fail_when_engine_token_not_canceled()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<SelfCanceledModule, NoArgs, int, int>(
                moduleTypeId: "oce",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new SelfCanceledModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p", maxConcurrency: 0)
                    .Step<NoArgs, int>("s1", moduleTypeId: "oce", args: new NoArgs())
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p")
                    .Pipeline<int, int>()
                    .Invoke(0))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("E_UNEXPECTED_CANCELLATION", outcome.Code);
    }

    [Fact]
    public async Task ParallelSlot_maps_module_thrown_OCE_to_canceled_when_flow_token_is_canceled()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ThrowIfCanceledModule, NoArgs, int, int>(
                moduleTypeId: "throw_if_canceled",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ThrowIfCanceledModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call("c1", moduleTypeId: "throw_if_canceled", args: new NoArgs())
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                static async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: cts.Token,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Canceled, outcome.Value[0].Outcome.Kind);
    }

    [Fact]
    public async Task PipelineSlot_maps_module_thrown_OCE_to_canceled_when_flow_token_is_canceled()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ThrowIfCanceledModule, NoArgs, int, int>(
                moduleTypeId: "throw_if_canceled",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ThrowIfCanceledModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p", maxConcurrency: 0)
                    .Step<NoArgs, int>("s1", moduleTypeId: "throw_if_canceled", args: new NoArgs())
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p")
                    .Pipeline<int, int>()
                    .Invoke(0))
            .Build();

        var host = new FlowHost(registry, catalog);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: cts.Token,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.Equal(OutcomeKind.Canceled, outcome.Kind);
    }

    [Fact]
    public async Task ParallelSlot_timeout_requests_best_effort_attempt_cancellation()
    {
        var module = new HangUntilCanceledModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<HangUntilCanceledModule, NoArgs, int, int>(
                moduleTypeId: "hang",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call(
                        "c1",
                        moduleTypeId: "hang",
                        args: new NoArgs(),
                        enabled: true,
                        policy: new CallPolicy(timeoutMs: 5_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                static async ctx =>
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

        Assert.True(module.WaitForCancellation(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task PipelineSlot_timeout_requests_best_effort_attempt_cancellation()
    {
        var module = new HangUntilCanceledModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<HangUntilCanceledModule, NoArgs, int, int>(
                moduleTypeId: "hang",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p", maxConcurrency: 0)
                    .Step<NoArgs, int>(
                        "s1",
                        moduleTypeId: "hang",
                        args: new NoArgs(),
                        policy: new CallPolicy(timeoutMs: 5_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p")
                    .Pipeline<int, int>()
                    .Invoke(0))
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

        Assert.True(module.WaitForCancellation(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ParallelSlot_timeout_is_cooperative_and_waits_for_module_to_complete()
    {
        var module = new DelayAfterCancellationModule(postCancelDelay: TimeSpan.FromSeconds(3));
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayAfterCancellationModule, NoArgs, int, int>(
                moduleTypeId: "delay_after_cancel",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call(
                        "c1",
                        moduleTypeId: "delay_after_cancel",
                        args: new NoArgs(),
                        enabled: true,
                        policy: new CallPolicy(timeoutMs: 5_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                static async ctx =>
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
        await module.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(
            () => outcomeTask.WaitAsync(TimeSpan.FromMilliseconds(250)));

        time.Advance(TimeSpan.FromSeconds(3));
        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Timeout, outcome.Value[0].Outcome.Kind);
        Assert.Equal(OutcomeCodes.Timeout, outcome.Value[0].Outcome.Code);
    }

    [Fact]
    public async Task PipelineSlot_timeout_is_cooperative_and_waits_for_module_to_complete()
    {
        var module = new DelayAfterCancellationModule(postCancelDelay: TimeSpan.FromSeconds(3));
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayAfterCancellationModule, NoArgs, int, int>(
                moduleTypeId: "delay_after_cancel",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p", maxConcurrency: 0)
                    .Step<NoArgs, int>(
                        "s1",
                        moduleTypeId: "delay_after_cancel",
                        args: new NoArgs(),
                        policy: new CallPolicy(timeoutMs: 5_000, gate: default, bulkhead: default, memo: default))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p")
                    .Pipeline<int, int>()
                    .Invoke(0))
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
        await module.CancellationObserved.WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(
            () => outcomeTask.WaitAsync(TimeSpan.FromMilliseconds(250)));

        time.Advance(TimeSpan.FromSeconds(3));
        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(OutcomeKind.Timeout, outcome.Kind);
        Assert.Equal(OutcomeCodes.Timeout, outcome.Code);
    }

    [Fact]
    public async Task ParallelSlot_hedge_waits_for_loser_to_complete_before_returning()
    {
        var module = new HedgeLoserIgnoresCancellationModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<HedgeLoserIgnoresCancellationModule, NoArgs, int, int>(
                moduleTypeId: "ignore_cancel",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 0)
                    .Call(
                        callId: "c1",
                        moduleTypeId: "ignore_cancel",
                        args: new NoArgs(),
                        enabled: true,
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                static async ctx =>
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
        await module.FirstStarted.WaitAsync(TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromMilliseconds(10));
        await module.SecondStarted.WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(
            () => outcomeTask.WaitAsync(TimeSpan.FromMilliseconds(250)));

        module.CompleteFirst(Outcome<int>.Fail("E_LOSER"));

        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Ok, outcome.Value[0].Outcome.Kind);
        Assert.Equal(123, outcome.Value[0].Outcome.Value);
    }

    [Fact]
    public async Task PipelineSlot_hedge_waits_for_loser_to_complete_before_returning()
    {
        var module = new HedgeLoserIgnoresCancellationModule();
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<HedgeLoserIgnoresCancellationModule, NoArgs, int, int>(
                moduleTypeId: "ignore_cancel",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p", maxConcurrency: 0)
                    .Step<NoArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "ignore_cancel",
                        args: new NoArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p")
                    .Pipeline<int, int>()
                    .Invoke(0))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(30),
            timeProvider: time,
            slotPlans);

        var outcomeTask = host.ExecuteAsync<int>("f1", flow).AsTask();
        await module.FirstStarted.WaitAsync(TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromMilliseconds(10));
        await module.SecondStarted.WaitAsync(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(
            () => outcomeTask.WaitAsync(TimeSpan.FromMilliseconds(250)));

        module.CompleteFirst(Outcome<int>.Fail("E_LOSER"));

        var outcome = await outcomeTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(123, outcome.Value);
    }
}
