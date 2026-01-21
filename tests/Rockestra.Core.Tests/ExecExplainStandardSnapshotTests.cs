using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainStandardSnapshotTests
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
        private readonly List<(int TargetCount, TaskCompletionSource<bool> Tcs)> _executionWaiters = new();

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

    private sealed class AddModule(int delta) : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + delta));
    }

    [Fact]
    public async Task Standard_explain_exports_canonical_json_snapshot()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var retryModule = new ControlledAsyncModule();
        var hedgeModule = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "retry_mod",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: retryModule)
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "hedge_mod",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: hedgeModule)
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "pipe_add_1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 1))
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "pipe_add_2",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 2))
            .Build();

        var retryPolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: new RetryPolicy(maxAttempts: 2, on: RetryOn.Fail));

        var hedgePolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1));

        var metadata = new PlanMetadata(
            planId: "plan_1",
            artifactHash: "sha256:abc",
            blueprintVersion: "bp_1",
            engineVersion: "eng_1");

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c_retry", moduleTypeId: "retry_mod", args: new IdentityArgs(), enabled: true, policy: retryPolicy)
                    .Call("c_hedge", moduleTypeId: "hedge_mod", args: new IdentityArgs(), enabled: true, policy: hedgePolicy)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe")
                    .Step<IdentityArgs, int>("s1", moduleTypeId: "pipe_add_1", args: new IdentityArgs())
                    .Step<IdentityArgs, int>("s2", moduleTypeId: "pipe_add_2", args: new IdentityArgs())
                    .Build())
            .Build(metadata);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    var sum = 0;
                    for (var i = 0; i < outcomes.Length; i++)
                    {
                        if (outcomes[i].Outcome.IsOk)
                        {
                            sum += outcomes[i].Outcome.Value;
                        }
                    }

                    return await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(sum);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Standard);

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await retryModule.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        await hedgeModule.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(10));

        retryModule.CompleteFail(index: 0, code: "nope");
        await retryModule.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        retryModule.CompleteOk(index: 1, value: 10);

        await hedgeModule.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        hedgeModule.CompleteOk(index: 1, value: 20);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(33, outcome.Value);

        Assert.True(flow.TryGetExecExplain(out var explain));
        var json = ExecExplainJson.ExportJson(explain);

        GoldenFile.AssertEqual(json, "Snapshots/ExecExplainStandardSnapshotTests.BasicFlow.golden.json");
    }
}
