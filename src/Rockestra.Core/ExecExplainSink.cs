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

    private readonly System.Collections.Concurrent.ConcurrentDictionary<NodeKey, ExecExplainNode> _nodes = new();
    private int _attemptEventCount;

    public ExecExplainSink(ExecutionExplain explain, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(explain);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _explain = explain;
        _timeProvider = timeProvider;
        _maxAttemptEventsTotal = ExecExplainSinkDefaults.MaxAttemptEventsTotal;
    }

    public void Write<TEvent>(in TEvent evt)
    {
        if (_explain.Level < ExplainLevel.Standard)
        {
            return;
        }

        if (Interlocked.Increment(ref _attemptEventCount) > _maxAttemptEventsTotal)
        {
            _explain.Truncated = true;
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

    internal void SnapshotParallelSlot<TIn, TOut>(string flowId, ParallelSlotPlan<TIn, TOut> plan)
    {
        _ = flowId;

        if (_explain.TryGetSlot(plan.SlotId, out _))
        {
            return;
        }

        var maxAttempts = _explain.Level >= ExplainLevel.Standard ? _explain.MaxAttemptsPerNode : 1;

        var calls = plan.Calls;
        var nodes = new ExecExplainNode[calls.Length];
        for (var i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            nodes[i] = new ExecExplainNode(
                ExecExplainNodeKind.Call,
                id: call.CallId,
                moduleTypeId: call.ModuleTypeId,
                enabled: call.Enabled,
                maxAttemptsPerNode: maxAttempts);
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

        var maxAttempts = _explain.Level >= ExplainLevel.Standard ? _explain.MaxAttemptsPerNode : 1;

        var steps = plan.Steps;
        var nodes = new ExecExplainNode[steps.Length];
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            var enabled = !step.IsOptional || step.DefaultEnabled;
            nodes[i] = new ExecExplainNode(
                ExecExplainNodeKind.Step,
                id: step.StepId,
                moduleTypeId: step.ModuleTypeId,
                enabled,
                maxAttemptsPerNode: maxAttempts);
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
        if (nodes.Length != results.Length)
        {
            return;
        }

        for (var i = 0; i < nodes.Length; i++)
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

