using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ShadowDeferralTests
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

    private sealed record DelayArgs(int DelayMs);

    private sealed class DelayModule : IModule<DelayArgs, int, int>
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Completed => _completed.Task;

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<DelayArgs, int> ctx)
        {
            _started.TrySetResult();
            await Task.Delay(TimeSpan.FromMilliseconds(ctx.Args.DelayMs), ctx.TimeProvider, ctx.CancellationToken);
            _completed.TrySetResult();
            return Outcome<int>.Ok(ctx.Input);
        }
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
    public async Task DeferShadow_awaits_deferred_work_before_returning_when_within_cap()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                ctx =>
                {
                    var shadow = ctx.Call(callId: "shadow", moduleTypeId: "delay")
                        .With(new DelayArgs(DelayMs: 5))
                        .Invoke<int, int>(0);

                    ctx.DeferShadow(shadow, maxExtraWaitMs: 10);
                    return new ValueTask<Outcome<int>>(Outcome<int>.Ok(123));
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.Started;

        for (var i = 0; i < 5 && !hostTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        var outcome = await hostTask;
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
        Assert.True(module.Completed.IsCompleted);
    }

    [Fact]
    public async Task DeferShadow_does_not_wait_past_cap()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var cleanupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = new WaitForCancellationThenGateModule(cleanupGate.Task);
        Task<Outcome<int>>? shadowTask = null;

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<WaitForCancellationThenGateModule, WaitForCancellationArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                ctx =>
                {
                    var shadow = ctx.Call(callId: "shadow", moduleTypeId: "delay")
                        .With(new WaitForCancellationArgs())
                        .Invoke<int, int>(0);

                    shadowTask = shadow.AsTask();
                    ctx.DeferShadow(shadowTask, maxExtraWaitMs: 10);
                    return new ValueTask<Outcome<int>>(Outcome<int>.Ok(123));
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.Started;
        Assert.NotNull(shadowTask);
        Assert.False(shadowTask.IsCompleted);
        Assert.False(module.Canceled.IsCompleted);
        Assert.False(hostTask.IsCompleted);

        for (var i = 0; i < 5; i++)
        {
            await YieldToThreadPool();
        }

        for (var i = 0; i < 5000 && !module.Canceled.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        Assert.True(module.Canceled.IsCompleted);

        for (var i = 0; i < 5; i++)
        {
            await YieldToThreadPool();
        }

        Assert.False(hostTask.IsCompleted);

        cleanupGate.TrySetResult();
        var outcome = await hostTask;
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
        Assert.True(module.Completed.IsCompleted);
        Assert.True(shadowTask.IsCompleted);
    }

    [Fact]
    public async Task DeferShadow_awaits_deferred_work_when_flow_outcome_is_async()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var outcomeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var shadow = ctx.Call(callId: "shadow", moduleTypeId: "delay")
                        .With(new DelayArgs(DelayMs: 5))
                        .Invoke<int, int>(0);

                    ctx.DeferShadow(shadow, maxExtraWaitMs: 10);
                    await outcomeGate.Task;
                    return Outcome<int>.Ok(123);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.Started;
        outcomeGate.TrySetResult();

        for (var i = 0; i < 4 && !hostTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        Assert.False(hostTask.IsCompleted);

        for (var i = 0; i < 5 && !hostTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        var outcome = await hostTask;
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
        Assert.True(module.Completed.IsCompleted);

    }

    [Fact]
    public async Task DeferShadow_awaits_deferred_work_when_flow_throws_synchronously()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new DelayModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayModule, DelayArgs, int, int>(
                moduleTypeId: "delay",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                ctx =>
                {
                    var shadow = ctx.Call(callId: "shadow", moduleTypeId: "delay")
                        .With(new DelayArgs(DelayMs: 5))
                        .Invoke<int, int>(0);

                    ctx.DeferShadow(shadow, maxExtraWaitMs: 10);
                    throw new InvalidOperationException("boom");
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow().AddSeconds(1),
            timeProvider);

        var hostTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.Started;

        for (var i = 0; i < 4 && !hostTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        Assert.False(hostTask.IsCompleted);

        for (var i = 0; i < 5 && !hostTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        var outcome = await hostTask;
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal(ErrorCodes.UnhandledException, outcome.Code);
        Assert.True(module.Completed.IsCompleted);
    }
}
