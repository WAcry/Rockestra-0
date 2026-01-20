using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class AttemptEvidenceSinkTests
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

    private sealed class TestSink : IRockestraSink
    {
        private readonly object _lock = new();
        private readonly List<object> _events = new();

        public void Write<TEvent>(in TEvent evt)
        {
            lock (_lock)
            {
                _events.Add(evt!);
            }
        }

        public object[] GetSnapshot()
        {
            lock (_lock)
            {
                return _events.ToArray();
            }
        }
    }

    [Fact]
    public async Task ParallelSlot_retry_emits_attempts_and_winner_via_sink()
    {
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            retry: new RetryPolicy(maxAttempts: 2, on: RetryOn.Fail));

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
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteFail(index: 0, code: "nope");

        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteOk(index: 1, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Ok, outcome.Value[0].Outcome.Kind);

        var snapshot = sink.GetSnapshot();

        var startedCount = 0;
        var retryStartedCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptStarted started)
            {
                continue;
            }

            if (started.CallId != "c1")
            {
                continue;
            }

            startedCount++;
            if (started.AttemptKind == AttemptKind.Retry)
            {
                retryStartedCount++;
            }
        }

        Assert.Equal(2, startedCount);
        Assert.Equal(1, retryStartedCount);

        var completedCount = 0;
        var hasInitialFail = false;
        var hasRetryOk = false;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptCompleted completed)
            {
                continue;
            }

            if (completed.CallId != "c1")
            {
                continue;
            }

            completedCount++;
            hasInitialFail |= completed.AttemptOrdinal == 1 && completed.AttemptKind == AttemptKind.Initial && completed.OutcomeKind == OutcomeKind.Fail;
            hasRetryOk |= completed.AttemptOrdinal == 2 && completed.AttemptKind == AttemptKind.Retry && completed.OutcomeKind == OutcomeKind.Ok;
        }

        Assert.Equal(2, completedCount);
        Assert.True(hasInitialFail);
        Assert.True(hasRetryOk);

        var winnerCount = 0;
        var winnerOrdinal = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.CallId != "c1")
            {
                continue;
            }

            winnerCount++;
            winnerOrdinal = winner.WinnerAttemptOrdinal;
        }

        Assert.Equal(1, winnerCount);
        Assert.Equal(2, winnerOrdinal);
    }

    [Fact]
    public async Task ParallelSlot_hedge_emits_hedge_triggered_and_winner_via_sink()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1));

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
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(10));
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteOk(index: 1, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Ok, outcome.Value[0].Outcome.Kind);
        Assert.Equal(123, outcome.Value[0].Outcome.Value);

        var snapshot = sink.GetSnapshot();

        var hedgeCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not HedgeTriggered hedge)
            {
                continue;
            }

            if (hedge.CallId != "c1")
            {
                continue;
            }

            hedgeCount++;
        }

        Assert.Equal(1, hedgeCount);

        var winnerCount = 0;
        var winnerOrdinal = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.CallId != "c1")
            {
                continue;
            }

            winnerCount++;
            winnerOrdinal = winner.WinnerAttemptOrdinal;
        }

        Assert.Equal(1, winnerCount);
        Assert.Equal(2, winnerOrdinal);
    }

    [Fact]
    public async Task ParallelSlot_retry_plus_hedge_emits_both_kinds_via_sink()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1));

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
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<CallOutcome<int>[]>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteFail(index: 0, code: "nope");
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(10));
        await module.WaitForExecutionsAsync(3).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteOk(index: 2, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Ok, outcome.Value[0].Outcome.Kind);
        Assert.Equal(123, outcome.Value[0].Outcome.Value);

        var snapshot = sink.GetSnapshot();

        var startedCount = 0;
        var hasRetry = false;
        var hasHedge = false;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptStarted started)
            {
                continue;
            }

            if (started.CallId != "c1")
            {
                continue;
            }

            startedCount++;
            hasRetry |= started.AttemptKind == AttemptKind.Retry;
            hasHedge |= started.AttemptKind == AttemptKind.Hedge;
        }

        Assert.Equal(3, startedCount);
        Assert.True(hasRetry);
        Assert.True(hasHedge);

        var completedCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptCompleted completed)
            {
                continue;
            }

            if (completed.CallId != "c1")
            {
                continue;
            }

            Assert.Equal("f1", completed.FlowId);
            completedCount++;
        }

        Assert.True(completedCount > 0);

        var hedgeCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not HedgeTriggered hedge)
            {
                continue;
            }

            if (hedge.CallId != "c1")
            {
                continue;
            }

            hedgeCount++;
        }

        Assert.Equal(1, hedgeCount);

        var winnerCount = 0;
        var winnerOrdinal = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.CallId != "c1")
            {
                continue;
            }

            winnerCount++;
            winnerOrdinal = winner.WinnerAttemptOrdinal;
        }

        Assert.Equal(1, winnerCount);
        Assert.Equal(3, winnerOrdinal);
    }

    [Fact]
    public async Task PipelineSlot_retry_emits_attempts_and_winner_via_sink()
    {
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            retry: new RetryPolicy(maxAttempts: 2, on: RetryOn.Fail));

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
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteFail(index: 0, code: "nope");

        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteOk(index: 1, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(123, outcome.Value);

        var snapshot = sink.GetSnapshot();

        var startedCount = 0;
        var retryStartedCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptStarted started)
            {
                continue;
            }

            if (started.StepId != "s1")
            {
                continue;
            }

            startedCount++;
            if (started.AttemptKind == AttemptKind.Retry)
            {
                retryStartedCount++;
            }
        }

        Assert.Equal(2, startedCount);
        Assert.Equal(1, retryStartedCount);

        var completedCount = 0;
        var hasInitialFail = false;
        var hasRetryOk = false;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptCompleted completed)
            {
                continue;
            }

            if (completed.StepId != "s1")
            {
                continue;
            }

            completedCount++;
            hasInitialFail |= completed.AttemptOrdinal == 1 && completed.AttemptKind == AttemptKind.Initial && completed.OutcomeKind == OutcomeKind.Fail;
            hasRetryOk |= completed.AttemptOrdinal == 2 && completed.AttemptKind == AttemptKind.Retry && completed.OutcomeKind == OutcomeKind.Ok;
        }

        Assert.Equal(2, completedCount);
        Assert.True(hasInitialFail);
        Assert.True(hasRetryOk);

        var winnerCount = 0;
        var winnerOrdinal = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.StepId != "s1")
            {
                continue;
            }

            winnerCount++;
            winnerOrdinal = winner.WinnerAttemptOrdinal;
        }

        Assert.Equal(1, winnerCount);
        Assert.Equal(2, winnerOrdinal);
    }

    [Fact]
    public async Task PipelineSlot_retry_policy_initial_ok_emits_flow_id_via_sink()
    {
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            retry: new RetryPolicy(maxAttempts: 2, on: RetryOn.Fail));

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
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteOk(index: 0, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(123, outcome.Value);

        var snapshot = sink.GetSnapshot();

        var startedCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptStarted started)
            {
                continue;
            }

            if (started.StepId != "s1")
            {
                continue;
            }

            Assert.Equal("f1", started.FlowId);
            Assert.Equal(AttemptKind.Initial, started.AttemptKind);
            Assert.Equal(1, started.AttemptOrdinal);
            startedCount++;
        }

        Assert.Equal(1, startedCount);

        var completedCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptCompleted completed)
            {
                continue;
            }

            if (completed.StepId != "s1")
            {
                continue;
            }

            Assert.Equal("f1", completed.FlowId);
            Assert.Equal(AttemptKind.Initial, completed.AttemptKind);
            Assert.Equal(1, completed.AttemptOrdinal);
            Assert.Equal(OutcomeKind.Ok, completed.OutcomeKind);
            completedCount++;
        }

        Assert.Equal(1, completedCount);

        var winnerCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.StepId != "s1")
            {
                continue;
            }

            Assert.Equal("f1", winner.FlowId);
            Assert.Equal(1, winner.WinnerAttemptOrdinal);
            winnerCount++;
        }

        Assert.Equal(1, winnerCount);
    }

    [Fact]
    public async Task PipelineSlot_hedge_emits_hedge_triggered_and_winner_via_sink()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1));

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
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(10));
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteOk(index: 1, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(123, outcome.Value);

        var snapshot = sink.GetSnapshot();

        var hedgeCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not HedgeTriggered hedge)
            {
                continue;
            }

            if (hedge.StepId != "s1")
            {
                continue;
            }

            hedgeCount++;
        }

        Assert.Equal(1, hedgeCount);

        var winnerCount = 0;
        var winnerOrdinal = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.StepId != "s1")
            {
                continue;
            }

            winnerCount++;
            winnerOrdinal = winner.WinnerAttemptOrdinal;
        }

        Assert.Equal(1, winnerCount);
        Assert.Equal(2, winnerOrdinal);
    }

    [Fact]
    public async Task PipelineSlot_retry_plus_hedge_emits_both_kinds_via_sink()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var module = new ControlledAsyncModule();
        var sink = new TestSink();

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
            hedge: new HedgePolicy(delayMs: 10, maxHedges: 1));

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
            slotPlans)
        {
            Sink = sink,
        };

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        module.CompleteFail(index: 0, code: "nope");
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(10));
        await module.WaitForExecutionsAsync(3).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteOk(index: 2, value: 123);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(123, outcome.Value);

        var snapshot = sink.GetSnapshot();

        var startedCount = 0;
        var hasRetry = false;
        var hasHedge = false;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not AttemptStarted started)
            {
                continue;
            }

            if (started.StepId != "s1")
            {
                continue;
            }

            Assert.Equal("f1", started.FlowId);
            startedCount++;
            hasRetry |= started.AttemptKind == AttemptKind.Retry;
            hasHedge |= started.AttemptKind == AttemptKind.Hedge;
        }

        Assert.Equal(3, startedCount);
        Assert.True(hasRetry);
        Assert.True(hasHedge);

        var hedgeCount = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not HedgeTriggered hedge)
            {
                continue;
            }

            if (hedge.StepId != "s1")
            {
                continue;
            }

            Assert.Equal("f1", hedge.FlowId);
            hedgeCount++;
        }

        Assert.Equal(1, hedgeCount);

        var winnerCount = 0;
        var winnerOrdinal = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is not WinnerChosen winner)
            {
                continue;
            }

            if (winner.StepId != "s1")
            {
                continue;
            }

            Assert.Equal("f1", winner.FlowId);
            winnerCount++;
            winnerOrdinal = winner.WinnerAttemptOrdinal;
        }

        Assert.Equal(1, winnerCount);
        Assert.Equal(3, winnerOrdinal);
    }
}
