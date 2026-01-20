using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ShadowDeferralTests
{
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

    private sealed class DelayIgnoringCancellationModule : IModule<DelayArgs, int, int>
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Completed => _completed.Task;

        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<DelayArgs, int> ctx)
        {
            _started.TrySetResult();
            await Task.Delay(TimeSpan.FromMilliseconds(ctx.Args.DelayMs), ctx.TimeProvider, CancellationToken.None);
            _completed.TrySetResult();
            return Outcome<int>.Ok(ctx.Input);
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
            await Task.Yield();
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
        var module = new DelayIgnoringCancellationModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<DelayIgnoringCancellationModule, DelayArgs, int, int>(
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
                        .With(new DelayArgs(DelayMs: 100))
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

        for (var i = 0; i < 10 && !hostTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await Task.Yield();
        }

        Assert.True(hostTask.IsCompleted);
        var outcome = await hostTask;
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
        Assert.False(module.Completed.IsCompleted);

        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        await module.Completed;
    }
}

