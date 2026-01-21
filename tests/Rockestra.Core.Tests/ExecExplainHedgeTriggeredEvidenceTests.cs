using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainHedgeTriggeredEvidenceTests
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

    [Fact]
    public async Task ParallelSlot_hedge_attempt_includes_trigger_evidence_in_standard_explain()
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

        const int delayMs = 100;

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: delayMs, maxHedges: 1));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "ctrl", args: new IdentityArgs(), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(7);

                    return outcomes[0].Outcome;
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

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(delayMs));
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteOk(index: 1, value: 7);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(7, outcome.Value);

        Assert.True(flow.TryGetExecExplain(out var explain));
        var json = ExecExplainJson.ExportJson(explain);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var slot = FindSlot(root, "cg");
        var call = FindNode(slot, "calls", "call_id", "c1");
        var attempt2 = FindAttempt(call.GetProperty("attempts"), ordinal: 2);

        Assert.True(attempt2.TryGetProperty("hedge", out var hedge));
        Assert.Equal(delayMs, hedge.GetProperty("delay_ms").GetInt32());
        Assert.Equal(delayMs, hedge.GetProperty("triggered_after_ms").GetInt32());
    }

    [Fact]
    public async Task PipelineSlot_hedge_attempt_includes_trigger_evidence_in_standard_explain()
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

        const int delayMs = 100;

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: new HedgePolicy(delayMs: delayMs, maxHedges: 1));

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

        flow.EnableExecExplain(ExplainLevel.Standard);

        var executeTask = host.ExecuteAsync<int>("f1", flow).AsTask();

        await module.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMilliseconds(delayMs));
        await module.WaitForExecutionsAsync(2).WaitAsync(TimeSpan.FromSeconds(5));

        module.CompleteOk(index: 1, value: 7);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(7, outcome.Value);

        Assert.True(flow.TryGetExecExplain(out var explain));
        var json = ExecExplainJson.ExportJson(explain);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var slot = FindSlot(root, "pipe");
        var step = FindNode(slot, "steps", "step_id", "s1");
        var attempt2 = FindAttempt(step.GetProperty("attempts"), ordinal: 2);

        Assert.True(attempt2.TryGetProperty("hedge", out var hedge));
        Assert.Equal(delayMs, hedge.GetProperty("delay_ms").GetInt32());
        Assert.Equal(delayMs, hedge.GetProperty("triggered_after_ms").GetInt32());
    }

    private static JsonElement FindSlot(JsonElement root, string slotId)
    {
        foreach (var slot in root.GetProperty("slots").EnumerateArray())
        {
            if (string.Equals(slot.GetProperty("slot_id").GetString(), slotId, StringComparison.Ordinal))
            {
                return slot;
            }
        }

        throw new InvalidOperationException($"Slot not found. slot_id='{slotId}'.");
    }

    private static JsonElement FindNode(JsonElement slot, string arrayPropertyName, string idPropertyName, string nodeId)
    {
        foreach (var node in slot.GetProperty(arrayPropertyName).EnumerateArray())
        {
            if (string.Equals(node.GetProperty(idPropertyName).GetString(), nodeId, StringComparison.Ordinal))
            {
                return node;
            }
        }

        throw new InvalidOperationException($"Node not found. id='{nodeId}'.");
    }

    private static JsonElement FindAttempt(JsonElement attempts, int ordinal)
    {
        foreach (var attempt in attempts.EnumerateArray())
        {
            if (attempt.GetProperty("ordinal").GetInt32() == ordinal)
            {
                return attempt;
            }
        }

        throw new InvalidOperationException($"Attempt not found. ordinal={ordinal}.");
    }
}

