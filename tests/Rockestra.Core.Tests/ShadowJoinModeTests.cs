using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ShadowJoinModeTests
{
    private static Task YieldToThreadPool()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadPool.UnsafeQueueUserWorkItem(static t => t.TrySetResult(), tcs, preferLocal: false);
        return tcs.Task;
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record WaitForCancellationArgs;

    private sealed class WaitForCancellationThenGateModule : IModule<WaitForCancellationArgs, int, int>
    {
        private readonly Task _cleanupGate;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WaitForCancellationThenGateModule(Task cleanupGate)
        {
            ArgumentNullException.ThrowIfNull(cleanupGate);
            _cleanupGate = cleanupGate;
        }

        public Task Started => _started.Task;

        public Task Canceled => _canceled.Task;

        public Task Completed => _completed.Task;

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<WaitForCancellationArgs, int> ctx)
        {
            _started.TrySetResult();

            try
            {
                if (!ctx.CancellationToken.IsCancellationRequested)
                {
                    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = ctx.CancellationToken.Register(
                        static state => ((TaskCompletionSource)state!).TrySetResult(),
                        canceled);

                    await canceled.Task.ConfigureAwait(false);
                }

                _canceled.TrySetResult();
                await _cleanupGate.ConfigureAwait(false);
                return Outcome<int>.Ok(ctx.Input);
            }
            finally
            {
                _completed.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task Shadow_join_flow_end_does_not_join_until_flow_end()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var cleanupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new WaitForCancellationThenGateModule(cleanupGate.Task);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<WaitForCancellationThenGateModule, WaitForCancellationArgs, int, int>(
                moduleTypeId: "m1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<WaitForCancellationArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "m1",
                        args: new WaitForCancellationArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.FlowEnd)))
                    .Build())
            .Build();

        var pipelineReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["p"],
                async ctx =>
                {
                    var outcome = await ctx.Slot("p").Pipeline<int>().Invoke(42);

                    pipelineReturned.TrySetResult();
                    Assert.True(outcome.IsOk);
                    Assert.Equal(42, outcome.Value);
                    Assert.False(module.Canceled.IsCompleted);
                    Assert.False(module.Completed.IsCompleted);

                    await allowReturn.Task;
                    return Outcome<int>.Ok(123);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider,
            slotPlans);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.Started;
        await pipelineReturned.Task;

        allowReturn.TrySetResult();

        for (var i = 0; i < 5; i++)
        {
            await YieldToThreadPool();
        }

        Assert.False(hostTask.IsCompleted);
        Assert.False(module.Canceled.IsCompleted);

        timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        for (var i = 0; i < 50 && !module.Canceled.IsCompleted; i++)
        {
            await YieldToThreadPool();
        }

        Assert.True(module.Canceled.IsCompleted);
        Assert.False(hostTask.IsCompleted);

        cleanupGate.TrySetResult();

        var outcome2 = await hostTask;
        Assert.True(outcome2.IsOk);
        Assert.Equal(123, outcome2.Value);
        Assert.True(module.Completed.IsCompleted);
    }

    [Fact]
    public async Task Shadow_join_step_end_joins_before_pipeline_continues()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var cleanupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new WaitForCancellationThenGateModule(cleanupGate.Task);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<WaitForCancellationThenGateModule, WaitForCancellationArgs, int, int>(
                moduleTypeId: "m1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<WaitForCancellationArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "m1",
                        args: new WaitForCancellationArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd)))
                    .Build())
            .Build();

        var pipelineReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["p"],
                async ctx =>
                {
                    var outcome = await ctx.Slot("p").Pipeline<int>().Invoke(42);
                    pipelineReturned.TrySetResult();
                    Assert.True(outcome.IsOk);
                    Assert.Equal(42, outcome.Value);
                    return Outcome<int>.Ok(123);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider,
            slotPlans);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.Started;

        timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        for (var i = 0; i < 50 && !module.Canceled.IsCompleted; i++)
        {
            await YieldToThreadPool();
        }

        Assert.True(module.Canceled.IsCompleted);
        Assert.False(pipelineReturned.Task.IsCompleted);
        Assert.False(hostTask.IsCompleted);

        cleanupGate.TrySetResult();

        var outcome2 = await hostTask;
        Assert.True(outcome2.IsOk);
        Assert.Equal(123, outcome2.Value);
        Assert.True(pipelineReturned.Task.IsCompleted);
        Assert.True(module.Completed.IsCompleted);
    }

    [Fact]
    public async Task Shadow_flush_joins_current_shadows_and_allows_new_registration()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var cleanupGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module1 = new WaitForCancellationThenGateModule(cleanupGate1.Task);

        var cleanupGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module2 = new WaitForCancellationThenGateModule(cleanupGate2.Task);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<WaitForCancellationThenGateModule, WaitForCancellationArgs, int, int>(
                moduleTypeId: "m1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module1)
            .AddSingleton<WaitForCancellationThenGateModule, WaitForCancellationArgs, int, int>(
                moduleTypeId: "m2",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module2)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p1")
                    .Step<WaitForCancellationArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "m1",
                        args: new WaitForCancellationArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.FlowEnd)))
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p2")
                    .Step<WaitForCancellationArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "m2",
                        args: new WaitForCancellationArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.FlowEnd)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["p1", "p2"],
                async ctx =>
                {
                    var o1 = await ctx.Slot("p1").Pipeline<int>().Invoke(42);
                    Assert.True(o1.IsOk);
                    Assert.Equal(42, o1.Value);

                    await ctx.Shadows.FlushAsync();
                    await ctx.Shadows.FlushAsync();

                    var o2 = await ctx.Slot("p2").Pipeline<int>().Invoke(42);
                    Assert.True(o2.IsOk);
                    Assert.Equal(42, o2.Value);

                    return Outcome<int>.Ok(123);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider,
            slotPlans);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module1.Started;

        for (var i = 0; i < 5; i++)
        {
            await YieldToThreadPool();
        }

        for (var i = 0; i < 5000 && !module1.Canceled.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        Assert.True(module1.Canceled.IsCompleted);
        Assert.False(hostTask.IsCompleted);

        cleanupGate1.TrySetResult();

        await module2.Started;

        for (var i = 0; i < 5; i++)
        {
            await YieldToThreadPool();
        }

        for (var i = 0; i < 5000 && !module2.Canceled.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        Assert.True(module2.Canceled.IsCompleted);
        Assert.False(hostTask.IsCompleted);

        cleanupGate2.TrySetResult();

        var outcome = await hostTask;
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
        Assert.True(module1.Completed.IsCompleted);
        Assert.True(module2.Completed.IsCompleted);
    }
}
