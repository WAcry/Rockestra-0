using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class RetryHedgeComboPolicyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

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

        public void CompleteRejected(int index, string code)
        {
            lock (_lock)
            {
                _tcs[index].TrySetResult(Outcome<int>.Rejected(code));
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
    public async Task ParallelSlot_combines_retry_and_hedge_with_unified_attempt_budget()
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
            retry: new RetryPolicy(maxAttempts: 3, on: RetryOn.Fail),
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 2));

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

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(99));
        await Task.Yield();
        Assert.Equal(1, module.Executions);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteFail(index: 0, code: "nope");
        await module.WaitForExecutionsAsync(3).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Yield();
        Assert.Equal(3, module.Executions);

        module.CompleteOk(index: 2, value: 123);

        var outcome = await executeTask;

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Ok, outcome.Value[0].Outcome.Kind);
        Assert.Equal(123, outcome.Value[0].Outcome.Value);
        Assert.True(module.GetToken(1).IsCancellationRequested);
    }

    [Fact]
    public async Task PipelineSlot_combines_retry_and_hedge_with_unified_attempt_budget()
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
            retry: new RetryPolicy(maxAttempts: 3, on: RetryOn.Fail),
            hedge: new HedgePolicy(delayMs: 100, maxHedges: 2));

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

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(99));
        await Task.Yield();
        Assert.Equal(1, module.Executions);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteRejected(index: 0, code: "reject");
        await Task.Yield();
        Assert.Equal(2, module.Executions);

        module.CompleteFail(index: 1, code: "nope");
        await module.WaitForExecutionsAsync(3).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Yield();
        Assert.Equal(3, module.Executions);

        module.CompleteOk(index: 2, value: 7);

        var outcome = await executeTask;

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(7, outcome.Value);
    }
}

