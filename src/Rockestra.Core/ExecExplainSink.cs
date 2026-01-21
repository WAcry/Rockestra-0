using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Rockestra.Core;

internal static class ExecExplainSinkDefaults
{
    public const int MaxAttemptsPerNode = 8;
    public const int MaxAttemptEventsTotal = 512;
}

internal sealed class ExecExplainSink : IRockestraSink
{
    private readonly ExecutionExplain _explain;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxAttemptEventsTotal;
    private readonly int _maxSlots;
    private readonly int _maxNodesPerSlot;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<NodeKey, ExecExplainNode> _nodes = new();
    private int _attemptEventCount;
    private int _slotCount;

    public ExecExplainSink(ExecutionExplain explain, TimeProvider timeProvider, ExecExplainEntryCaps entryCaps)
    {
        ArgumentNullException.ThrowIfNull(explain);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _explain = explain;
        _timeProvider = timeProvider;
        _maxAttemptEventsTotal = ExecExplainSinkDefaults.MaxAttemptEventsTotal;
        _maxSlots = entryCaps.MaxSlots;
        _maxNodesPerSlot = entryCaps.MaxNodesPerSlot;
    }

    public void Write<TEvent>(in TEvent evt)
    {
        if (_explain.Level < ExplainLevel.Standard)
        {
            return;
        }

        if (Interlocked.Increment(ref _attemptEventCount) > _maxAttemptEventsTotal)
        {
            _explain.MarkTruncated(ExecExplainTruncationCause.MaxAttemptEventsTotal);
            return;
        }

        if (typeof(TEvent) == typeof(AttemptStarted))
        {
            OnAttemptStarted(Unsafe.As<TEvent, AttemptStarted>(ref Unsafe.AsRef(in evt)));
            return;
        }

        if (typeof(TEvent) == typeof(AttemptCompleted))
        {
            OnAttemptCompleted(Unsafe.As<TEvent, AttemptCompleted>(ref Unsafe.AsRef(in evt)));
            return;
        }

        if (typeof(TEvent) == typeof(WinnerChosen))
        {
            OnWinnerChosen(Unsafe.As<TEvent, WinnerChosen>(ref Unsafe.AsRef(in evt)));
            return;
        }

        if (typeof(TEvent) == typeof(HedgeTriggered))
        {
            OnHedgeTriggered(Unsafe.As<TEvent, HedgeTriggered>(ref Unsafe.AsRef(in evt)));
        }
    }

    internal static ExecExplainSink? TryGetFrom(IRockestraSink? sink)
    {
        if (sink is null)
        {
            return null;
        }

        if (sink is ExecExplainSink exec)
        {
            return exec;
        }

        if (sink is MultiplexSink multiplex)
        {
            return TryGetFrom(multiplex.First) ?? TryGetFrom(multiplex.Second);
        }

        return null;
    }

    internal static void InitializeTraceIds(ExecutionExplain explain)
    {
        var activity = Activity.Current;
        if (activity is null)
        {
            explain.TraceId = ExecExplainTraceIds.DefaultTraceId;
            explain.SpanId = ExecExplainTraceIds.DefaultSpanId;
            return;
        }

        explain.TraceId = activity.TraceId.ToString();
        explain.SpanId = activity.SpanId.ToString();
    }

    internal void SetPlanMetadata(in PlanMetadata metadata)
    {
        _explain.PlanMetadata = metadata;
    }

    internal void SetRequestSummary(string flowId, int deadlineMs)
    {
        _explain.SetRequestSummary(flowId, deadlineMs);
    }

    internal void RecordRequestAttr(string key, string? value)
    {
        if (_explain.Level < ExplainLevel.Standard)
        {
            return;
        }

        _explain.TryRecordRequestAttr(key, value);
    }

    internal void SnapshotParallelSlot<TIn, TOut>(string flowId, ParallelSlotPlan<TIn, TOut> plan)
    {
        _ = flowId;

        if (_explain.TryGetSlot(plan.SlotId, out _))
        {
            return;
        }

        if (!TryAcquireSlotBudget())
        {
            return;
        }

        var maxAttempts = _explain.Level >= ExplainLevel.Standard ? _explain.MaxAttemptsPerNode : 1;

        var calls = plan.Calls;
        var maxNodes = Math.Min(calls.Length, _maxNodesPerSlot);
        if (maxNodes < calls.Length)
        {
            _explain.MarkTruncated(ExecExplainTruncationCause.MaxNodesPerSlot);
        }

        var nodes = maxNodes == 0 ? Array.Empty<ExecExplainNode>() : new ExecExplainNode[maxNodes];
        for (var i = 0; i < maxNodes; i++)
        {
            var call = calls[i];
            var node = new ExecExplainNode(
                ExecExplainNodeKind.Call,
                id: call.CallId,
                moduleTypeId: call.ModuleTypeId,
                enabled: call.Enabled,
                maxAttemptsPerNode: maxAttempts);
            node.CapturePolicy(call.Policy);
            nodes[i] = node;
        }

        var slot = _explain.GetOrAddSlot(new ExecExplainSlot(plan.SlotId, SlotKind.Parallel, plan.MaxConcurrency, nodes));

        var slotNodes = slot.Nodes;
        for (var i = 0; i < slotNodes.Length; i++)
        {
            var node = slotNodes[i];
            _nodes.TryAdd(new NodeKey(plan.SlotId, node.Id, ExecExplainNodeKind.Call), node);
        }
    }

    internal void SnapshotPipelineSlot<TStart, TEnd>(string flowId, PipelineSlotPlan<TStart, TEnd> plan)
    {
        _ = flowId;

        if (_explain.TryGetSlot(plan.SlotId, out _))
        {
            return;
        }

        if (!TryAcquireSlotBudget())
        {
            return;
        }

        var maxAttempts = _explain.Level >= ExplainLevel.Standard ? _explain.MaxAttemptsPerNode : 1;

        var steps = plan.Steps;
        var maxNodes = Math.Min(steps.Length, _maxNodesPerSlot);
        if (maxNodes < steps.Length)
        {
            _explain.MarkTruncated(ExecExplainTruncationCause.MaxNodesPerSlot);
        }

        var nodes = maxNodes == 0 ? Array.Empty<ExecExplainNode>() : new ExecExplainNode[maxNodes];
        for (var i = 0; i < maxNodes; i++)
        {
            var step = steps[i];
            var enabled = !step.IsOptional || step.DefaultEnabled;
            var node = new ExecExplainNode(
                ExecExplainNodeKind.Step,
                id: step.StepId,
                moduleTypeId: step.ModuleTypeId,
                enabled,
                maxAttemptsPerNode: maxAttempts);
            node.CapturePolicy(step.Policy);
            nodes[i] = node;
        }

        var slot = _explain.GetOrAddSlot(new ExecExplainSlot(plan.SlotId, SlotKind.Pipeline, plan.MaxConcurrency, nodes));

        var slotNodes = slot.Nodes;
        for (var i = 0; i < slotNodes.Length; i++)
        {
            var node = slotNodes[i];
            _nodes.TryAdd(new NodeKey(plan.SlotId, node.Id, ExecExplainNodeKind.Step), node);
        }
    }

    internal void RecordParallelSlotResults<TOut>(string slotId, CallOutcome<TOut>[] results)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        ArgumentNullException.ThrowIfNull(results);

        if (!_explain.TryGetSlot(slotId, out var slot))
        {
            return;
        }

        var nodes = slot.Nodes;
        var max = Math.Min(nodes.Length, results.Length);
        if (max == 0)
        {
            return;
        }

        if (nodes.Length != results.Length)
        {
            _explain.MarkTruncated(ExecExplainTruncationCause.MaxNodesPerSlot);
        }

        for (var i = 0; i < max; i++)
        {
            var node = nodes[i];
            var call = results[i];
            node.SetOutcome(call.LatencyMs, new OutcomeInfo(call.Outcome.Kind, NormalizeOutcomeCode(call.Outcome.Code)));
        }
    }

    internal void RecordPipelineStepResult(string slotId, string stepId, int latencyMs, in OutcomeInfo outcome)
    {
        if (!_nodes.TryGetValue(new NodeKey(slotId, stepId, ExecExplainNodeKind.Step), out var node))
        {
            return;
        }

        node.SetOutcome(latencyMs, in outcome);
    }

    internal void RecordEffectiveTimeout(string slotId, string nodeId, ExecExplainNodeKind nodeKind, int timeoutMs, ExecExplainTimeoutCode code)
    {
        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return;
        }

        node.TrySetEffectiveTimeout(timeoutMs, code);
    }

    internal void RecordGateDecision(string slotId, string nodeId, ExecExplainNodeKind nodeKind, ExecExplainGateDecision decision, ExecExplainGateReason reason)
    {
        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return;
        }

        node.SetGateDecision(decision, reason);
    }

    internal void RecordMemoDecision(string slotId, string nodeId, ExecExplainNodeKind nodeKind, ExecExplainMemoDecision decision, ExecExplainMemoReason reason)
    {
        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return;
        }

        node.SetMemoDecision(decision, reason);
    }

    internal void RecordBulkheadDecision(string slotId, string nodeId, ExecExplainNodeKind nodeKind, ExecExplainBulkheadDecision decision, ExecExplainBulkheadReason reason)
    {
        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return;
        }

        node.SetBulkheadDecision(decision, reason);
    }

    internal void RecordShadowDecision(string slotId, string nodeId, ExecExplainNodeKind nodeKind, ExecExplainShadowDecision decision, ExecExplainShadowReason reason)
    {
        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return;
        }

        node.SetShadowDecision(decision, reason);
    }

    internal bool TryRecordUserEvidence(string slotId, string nodeId, ExecExplainNodeKind nodeKind, string key, in ExecExplainUserEvidenceValue value)
    {
        if (_explain.Level < ExplainLevel.Full)
        {
            return false;
        }

        if (string.IsNullOrEmpty(slotId) || string.IsNullOrEmpty(nodeId))
        {
            return false;
        }

        ArgumentException.ThrowIfNullOrEmpty(key);

        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return false;
        }

        node.TryAddUserEvidence(key, in value);
        return true;
    }

    internal bool TrySetNestedExecExplain(string slotId, string nodeId, ExecExplainNodeKind nodeKind, ExecutionExplain nestedExplain)
    {
        if (_explain.Level < ExplainLevel.Full)
        {
            return false;
        }

        if (string.IsNullOrEmpty(slotId) || string.IsNullOrEmpty(nodeId))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(nestedExplain);

        if (!TryGetNode(slotId, nodeId, nodeKind, out var node))
        {
            return false;
        }

        return node.TrySetNestedExecExplain(nestedExplain);
    }

    private bool TryGetNode(string slotId, string nodeId, ExecExplainNodeKind kind, out ExecExplainNode node)
    {
        if (_nodes.TryGetValue(new NodeKey(slotId, nodeId, kind), out node!))
        {
            return true;
        }

        node = null!;
        return false;
    }

    private void OnAttemptStarted(in AttemptStarted started)
    {
        var nodeKind = started.CallId is not null ? ExecExplainNodeKind.Call : ExecExplainNodeKind.Step;
        var nodeId = started.CallId ?? started.StepId;
        if (nodeId is null)
        {
            return;
        }

        if (!_nodes.TryGetValue(new NodeKey(started.SlotId, nodeId, nodeKind), out var node))
        {
            return;
        }

        node.RecordAttemptStarted(started.AttemptOrdinal, started.AttemptKind, _timeProvider.GetTimestamp());
    }

    private void OnAttemptCompleted(in AttemptCompleted completed)
    {
        var nodeKind = completed.CallId is not null ? ExecExplainNodeKind.Call : ExecExplainNodeKind.Step;
        var nodeId = completed.CallId ?? completed.StepId;
        if (nodeId is null)
        {
            return;
        }

        if (!_nodes.TryGetValue(new NodeKey(completed.SlotId, nodeId, nodeKind), out var node))
        {
            return;
        }

        var latencyMs = 0;
        if (node.TryGetAttemptStartTimestamp(completed.AttemptOrdinal, out var startedAt) && startedAt != 0)
        {
            latencyMs = (int)_timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
        }

        node.RecordAttemptCompleted(
            completed.AttemptOrdinal,
            latencyMs,
            completed.OutcomeKind,
            NormalizeOutcomeCode(completed.OutcomeCode) ?? string.Empty);
    }

    private void OnWinnerChosen(in WinnerChosen winner)
    {
        var nodeKind = winner.CallId is not null ? ExecExplainNodeKind.Call : ExecExplainNodeKind.Step;
        var nodeId = winner.CallId ?? winner.StepId;
        if (nodeId is null)
        {
            return;
        }

        if (!_nodes.TryGetValue(new NodeKey(winner.SlotId, nodeId, nodeKind), out var node))
        {
            return;
        }

        node.SetWinnerAttemptOrdinal(winner.WinnerAttemptOrdinal);
    }

    private void OnHedgeTriggered(in HedgeTriggered triggered)
    {
        var nodeKind = triggered.CallId is not null ? ExecExplainNodeKind.Call : ExecExplainNodeKind.Step;
        var nodeId = triggered.CallId ?? triggered.StepId;
        if (nodeId is null)
        {
            return;
        }

        if (!_nodes.TryGetValue(new NodeKey(triggered.SlotId, nodeId, nodeKind), out var node))
        {
            return;
        }

        var triggeredAfterMs = 0;
        if (node.TryGetAttemptStartTimestamp(1, out var nodeStart) && nodeStart != 0)
        {
            var elapsed = _timeProvider.GetElapsedTime(nodeStart).TotalMilliseconds;
            if (elapsed >= int.MaxValue)
            {
                triggeredAfterMs = int.MaxValue;
            }
            else if (elapsed > 0)
            {
                triggeredAfterMs = (int)elapsed;
            }
        }

        node.RecordHedgeTriggered(triggered.AttemptOrdinal, triggered.DelayMs, triggeredAfterMs);
    }

    private bool TryAcquireSlotBudget()
    {
        if (Interlocked.Increment(ref _slotCount) <= _maxSlots)
        {
            return true;
        }

        _explain.MarkTruncated(ExecExplainTruncationCause.MaxSlots);
        return false;
    }

    private static string? NormalizeOutcomeCode(string code) => string.IsNullOrEmpty(code) ? null : code;

    private readonly record struct NodeKey(string SlotId, string NodeId, ExecExplainNodeKind Kind);
}

internal sealed class MultiplexSink : IRockestraSink
{
    public MultiplexSink(IRockestraSink first, IRockestraSink second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        First = first;
        Second = second;
    }

    public IRockestraSink First { get; }

    public IRockestraSink Second { get; }

    public void Write<TEvent>(in TEvent evt)
    {
        First.Write(in evt);
        Second.Write(in evt);
    }
}
