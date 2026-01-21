using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainStandardGovernanceEvidenceTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

    private sealed class ConstantModule(int value) : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(value));
    }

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
    public async Task ParallelSlot_standard_explain_includes_effective_policies_and_governance_decisions()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var bulkheadHoldModule = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ConstantModule, IdentityArgs, int, int>(
                moduleTypeId: "const",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ConstantModule(value: 1))
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "bulkhead_hold",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: bulkheadHoldModule)
            .Build();

        var gatePolicy = new CallPolicy(
            timeoutMs: 0,
            gate: new GatePolicy(attrs: [new GateAttr("k", "v")], rollout: GateRollout.Unset),
            bulkhead: default,
            memo: default);

        var memoPolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: new MemoPolicy(key: "k1", singleflight: false));

        var shadowPolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: default,
            shadow: new ShadowPolicy(sampleRate: 0, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg", maxConcurrency: 1)
                    .Call("c_gate_out", moduleTypeId: "const", args: new IdentityArgs(), enabled: true, policy: gatePolicy)
                    .Call("c_memo_leader", moduleTypeId: "const", args: new IdentityArgs(), enabled: true, policy: memoPolicy)
                    .Call("c_memo_hit", moduleTypeId: "const", args: new IdentityArgs(), enabled: true, policy: memoPolicy)
                    .Call("c_shadow_not_sampled", moduleTypeId: "const", args: new IdentityArgs(), enabled: true, policy: shadowPolicy)
                    .Call("c_bulkhead_hold", moduleTypeId: "bulkhead_hold", args: new IdentityArgs(), enabled: true)
                    .Call("c_bulkhead_reject", moduleTypeId: "const", args: new IdentityArgs(), enabled: true)
                    .Build())
            .Build();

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

                    return Outcome<int>.Ok(sum);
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

        await bulkheadHoldModule.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        bulkheadHoldModule.CompleteOk(index: 0, value: 1);

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(3, outcome.Value);

        Assert.True(flow.TryGetExecExplain(out var explain));
        var json = ExecExplainJson.ExportJson(explain);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var slot = FindSlot(root, "cg");

        var gateOutCall = FindNode(slot, "calls", "call_id", "c_gate_out");
        Assert.Equal("out", gateOutCall.GetProperty("gate").GetProperty("decision").GetString());
        Assert.Equal("attrs_mismatch", gateOutCall.GetProperty("gate").GetProperty("reason").GetString());

        var memoLeaderCall = FindNode(slot, "calls", "call_id", "c_memo_leader");
        Assert.Equal("miss", memoLeaderCall.GetProperty("memo").GetProperty("decision").GetString());
        Assert.Equal("completed_store", memoLeaderCall.GetProperty("memo").GetProperty("reason").GetString());

        var memoHitCall = FindNode(slot, "calls", "call_id", "c_memo_hit");
        Assert.Equal("hit", memoHitCall.GetProperty("memo").GetProperty("decision").GetString());
        Assert.Equal("completed_hit", memoHitCall.GetProperty("memo").GetProperty("reason").GetString());

        var shadowCall = FindNode(slot, "calls", "call_id", "c_shadow_not_sampled");
        Assert.Equal("not_sampled", shadowCall.GetProperty("shadow").GetProperty("decision").GetString());
        Assert.Equal("sample_rate_0", shadowCall.GetProperty("shadow").GetProperty("reason").GetString());

        var bulkheadRejectCall = FindNode(slot, "calls", "call_id", "c_bulkhead_reject");
        Assert.Equal("rejected", bulkheadRejectCall.GetProperty("bulkhead").GetProperty("decision").GetString());
        Assert.Equal("slot_rejected", bulkheadRejectCall.GetProperty("bulkhead").GetProperty("reason").GetString());

        Assert.True(bulkheadRejectCall.TryGetProperty("effective_policies", out _));
    }

    [Fact]
    public async Task PipelineSlot_standard_explain_includes_effective_policies_and_governance_decisions()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var bulkheadHoldModule = new ControlledAsyncModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ConstantModule, IdentityArgs, int, int>(
                moduleTypeId: "const",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ConstantModule(value: 1))
            .AddSingleton<ControlledAsyncModule, IdentityArgs, int, int>(
                moduleTypeId: "bulkhead_hold",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: bulkheadHoldModule)
            .Build();

        var gatePolicy = new CallPolicy(
            timeoutMs: 0,
            gate: new GatePolicy(attrs: [new GateAttr("k", "v")], rollout: GateRollout.Unset),
            bulkhead: default,
            memo: default);

        var memoPolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: new MemoPolicy(key: "k1", singleflight: false));

        var shadowPolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: default,
            hedge: default,
            shadow: new ShadowPolicy(sampleRate: 0, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd));

        var bulkheadPolicy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: new BulkheadPolicy(limitKey: "shared"),
            memo: default);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe_evidence")
                    .Step<IdentityArgs, int>("s_gate_out", moduleTypeId: "const", args: new IdentityArgs(), policy: gatePolicy)
                    .Step<IdentityArgs, int>("s_memo_leader", moduleTypeId: "const", args: new IdentityArgs(), policy: memoPolicy)
                    .Step<IdentityArgs, int>("s_memo_hit", moduleTypeId: "const", args: new IdentityArgs(), policy: memoPolicy)
                    .Step<IdentityArgs, int>("s_shadow_not_sampled", moduleTypeId: "const", args: new IdentityArgs(), policy: shadowPolicy)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe_hold", maxConcurrency: 1)
                    .Step<IdentityArgs, int>("s_hold", moduleTypeId: "bulkhead_hold", args: new IdentityArgs(), policy: bulkheadPolicy)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe_reject", maxConcurrency: 1)
                    .Step<IdentityArgs, int>("s_reject", moduleTypeId: "const", args: new IdentityArgs(), policy: bulkheadPolicy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var holdTask = ctx.Slot("pipe_hold")
                        .Pipeline<int, int>()
                        .Invoke(0)
                        .AsTask();

                    await bulkheadHoldModule.WaitForExecutionsAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

                    _ = await ctx.Slot("pipe_reject")
                        .Pipeline<int, int>()
                        .Invoke(0);

                    bulkheadHoldModule.CompleteOk(index: 0, value: 1);

                    var evidence = await ctx.Slot("pipe_evidence")
                        .Pipeline<int, int>()
                        .Invoke(0);

                    await holdTask.WaitAsync(TimeSpan.FromSeconds(5));

                    return evidence;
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

        var outcome = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(1, outcome.Value);

        Assert.True(flow.TryGetExecExplain(out var explain));
        var json = ExecExplainJson.ExportJson(explain);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var evidenceSlot = FindSlot(root, "pipe_evidence");

        var gateOutStep = FindNode(evidenceSlot, "steps", "step_id", "s_gate_out");
        Assert.Equal("out", gateOutStep.GetProperty("gate").GetProperty("decision").GetString());
        Assert.Equal("attrs_mismatch", gateOutStep.GetProperty("gate").GetProperty("reason").GetString());

        var memoLeaderStep = FindNode(evidenceSlot, "steps", "step_id", "s_memo_leader");
        Assert.Equal("miss", memoLeaderStep.GetProperty("memo").GetProperty("decision").GetString());
        Assert.Equal("completed_store", memoLeaderStep.GetProperty("memo").GetProperty("reason").GetString());

        var memoHitStep = FindNode(evidenceSlot, "steps", "step_id", "s_memo_hit");
        Assert.Equal("hit", memoHitStep.GetProperty("memo").GetProperty("decision").GetString());
        Assert.Equal("completed_hit", memoHitStep.GetProperty("memo").GetProperty("reason").GetString());

        var shadowStep = FindNode(evidenceSlot, "steps", "step_id", "s_shadow_not_sampled");
        Assert.Equal("not_sampled", shadowStep.GetProperty("shadow").GetProperty("decision").GetString());
        Assert.Equal("sample_rate_0", shadowStep.GetProperty("shadow").GetProperty("reason").GetString());

        var rejectSlot = FindSlot(root, "pipe_reject");
        var rejectStep = FindNode(rejectSlot, "steps", "step_id", "s_reject");

        Assert.Equal("rejected", rejectStep.GetProperty("bulkhead").GetProperty("decision").GetString());
        Assert.Equal("limit_rejected", rejectStep.GetProperty("bulkhead").GetProperty("reason").GetString());

        Assert.True(rejectStep.TryGetProperty("effective_policies", out _));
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
}
