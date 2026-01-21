using System.Collections.Concurrent;

namespace Rockestra.Core;

public sealed class ExecutionExplain
{
    private readonly List<ExecExplainSlot> _slots = new(capacity: 4);
    private readonly ConcurrentDictionary<string, ExecExplainSlot> _slotById = new(StringComparer.Ordinal);
    private int _truncationCauses;

    internal ExecutionExplain(ExplainLevel level, int maxAttemptsPerNode)
    {
        if (level == ExplainLevel.None)
        {
            throw new ArgumentException("Explain level must not be None.", nameof(level));
        }

        if (maxAttemptsPerNode <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerNode), maxAttemptsPerNode, "MaxAttemptsPerNode must be > 0.");
        }

        Level = level;
        MaxAttemptsPerNode = maxAttemptsPerNode;
    }

    public ExplainLevel Level { get; internal set; }

    public PlanMetadata PlanMetadata { get; internal set; } = PlanMetadata.Empty;

    public string TraceId { get; internal set; } = ExecExplainTraceIds.DefaultTraceId;

    public string SpanId { get; internal set; } = ExecExplainTraceIds.DefaultSpanId;

    public bool Truncated { get; internal set; }

    internal int MaxAttemptsPerNode { get; }

    internal IReadOnlyList<ExecExplainSlot> Slots => _slots;

    internal ExecExplainTruncationCause TruncationCauses
        => (ExecExplainTruncationCause)Volatile.Read(ref _truncationCauses);

    internal void MarkTruncated(ExecExplainTruncationCause cause)
    {
        Truncated = true;

        if (cause != ExecExplainTruncationCause.None)
        {
            Interlocked.Or(ref _truncationCauses, (int)cause);
        }
    }

    internal ExecExplainTruncationCause GetPrimaryTruncationCause()
    {
        var causes = TruncationCauses;

        if ((causes & ExecExplainTruncationCause.MaxSlots) != 0)
        {
            return ExecExplainTruncationCause.MaxSlots;
        }

        if ((causes & ExecExplainTruncationCause.MaxNodesPerSlot) != 0)
        {
            return ExecExplainTruncationCause.MaxNodesPerSlot;
        }

        if ((causes & ExecExplainTruncationCause.MaxAttemptEventsTotal) != 0)
        {
            return ExecExplainTruncationCause.MaxAttemptEventsTotal;
        }

        return ExecExplainTruncationCause.None;
    }

    internal bool TryGetSlot(string slotId, out ExecExplainSlot slot)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        return _slotById.TryGetValue(slotId, out slot!);
    }

    internal ExecExplainSlot GetOrAddSlot(ExecExplainSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);

        var existing = _slotById.GetOrAdd(slot.SlotId, slot);
        if (!ReferenceEquals(existing, slot))
        {
            return existing;
        }

        lock (_slots)
        {
            _slots.Add(slot);
        }

        return slot;
    }
}

internal static class ExecExplainTraceIds
{
    public const string DefaultTraceId = "00000000000000000000000000000000";
    public const string DefaultSpanId = "0000000000000000";
}

[Flags]
internal enum ExecExplainTruncationCause : byte
{
    None = 0,
    MaxSlots = 1 << 0,
    MaxNodesPerSlot = 1 << 1,
    MaxAttemptEventsTotal = 1 << 2,
}

internal enum ExecExplainNodeKind : byte
{
    Call = 0,
    Step = 1,
}

internal sealed class ExecExplainSlot
{
    private readonly ExecExplainNode[] _nodes;
    private readonly SlotKind _kind;
    private readonly int _maxConcurrency;

    public ExecExplainSlot(
        string slotId,
        SlotKind kind,
        int maxConcurrency,
        ExecExplainNode[] nodes)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        ArgumentNullException.ThrowIfNull(nodes);

        SlotId = slotId;
        _kind = kind;
        _maxConcurrency = maxConcurrency;
        _nodes = nodes;
    }

    public string SlotId { get; }

    public SlotKind Kind => _kind;

    public int MaxConcurrency => _maxConcurrency;

    public ReadOnlySpan<ExecExplainNode> Nodes => _nodes;
}

internal sealed class ExecExplainNode
{
    private readonly string _id;
    private readonly string _moduleTypeId;
    private readonly ExecExplainNodeKind _nodeKind;

    private int _enabled;
    private int _latencyMs;
    private OutcomeKind _outcomeKind = OutcomeKind.Unset;
    private string? _outcomeCode;

    private int _winnerAttemptOrdinal;
    private readonly AttemptRecord[] _attempts;
    private int _maxAttemptOrdinal;
    private int _droppedAttempts;

    public ExecExplainNode(
        ExecExplainNodeKind nodeKind,
        string id,
        string moduleTypeId,
        bool enabled,
        int maxAttemptsPerNode)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);

        if (maxAttemptsPerNode <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerNode), maxAttemptsPerNode, "MaxAttemptsPerNode must be > 0.");
        }

        _nodeKind = nodeKind;
        _id = id;
        _moduleTypeId = moduleTypeId;
        _enabled = enabled ? 1 : 0;
        _attempts = new AttemptRecord[maxAttemptsPerNode];
    }

    public ExecExplainNodeKind NodeKind => _nodeKind;

    public string Id => _id;

    public string ModuleTypeId => _moduleTypeId;

    public bool Enabled => Volatile.Read(ref _enabled) != 0;

    public int LatencyMs => Volatile.Read(ref _latencyMs);

    public OutcomeKind OutcomeKind => _outcomeKind;

    public string OutcomeCode => _outcomeCode ?? string.Empty;

    public int WinnerAttemptOrdinal => Volatile.Read(ref _winnerAttemptOrdinal);

    public int DroppedAttempts => Volatile.Read(ref _droppedAttempts);

    public ReadOnlySpan<AttemptRecord> Attempts => _attempts;

    public int MaxAttemptOrdinal => Volatile.Read(ref _maxAttemptOrdinal);

    public void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled ? 1 : 0);

    public void SetOutcome(int latencyMs, in OutcomeInfo outcome)
    {
        if (latencyMs < 0)
        {
            latencyMs = 0;
        }

        Volatile.Write(ref _latencyMs, latencyMs);
        _outcomeKind = outcome.Kind;
        _outcomeCode = outcome.Code;
    }

    public void SetWinnerAttemptOrdinal(int ordinal)
    {
        if (ordinal <= 0)
        {
            return;
        }

        Volatile.Write(ref _winnerAttemptOrdinal, ordinal);
    }

    public void RecordAttemptStarted(int attemptOrdinal, AttemptKind kind, long startTimestamp)
    {
        if (attemptOrdinal <= 0)
        {
            return;
        }

        if (attemptOrdinal > _attempts.Length)
        {
            Interlocked.Increment(ref _droppedAttempts);
            return;
        }

        UpdateMaxAttemptOrdinal(attemptOrdinal);

        ref var attempt = ref _attempts[attemptOrdinal - 1];
        attempt.Kind = kind;
        attempt.StartTimestamp = startTimestamp;
        attempt.Started = true;
    }

    public void RecordAttemptCompleted(int attemptOrdinal, int latencyMs, OutcomeKind outcomeKind, string outcomeCode)
    {
        if (attemptOrdinal <= 0)
        {
            return;
        }

        if (attemptOrdinal > _attempts.Length)
        {
            Interlocked.Increment(ref _droppedAttempts);
            return;
        }

        UpdateMaxAttemptOrdinal(attemptOrdinal);

        if (latencyMs < 0)
        {
            latencyMs = 0;
        }

        ref var attempt = ref _attempts[attemptOrdinal - 1];
        attempt.LatencyMs = latencyMs;
        attempt.OutcomeKind = outcomeKind;
        attempt.OutcomeCode = outcomeCode;
        attempt.Completed = true;
    }

    public void RecordHedgeTriggered(int attemptOrdinal, int delayMs, int triggeredAfterMs)
    {
        if (attemptOrdinal <= 0)
        {
            return;
        }

        if (attemptOrdinal > _attempts.Length)
        {
            Interlocked.Increment(ref _droppedAttempts);
            return;
        }

        if (delayMs < 0)
        {
            delayMs = 0;
        }

        if (triggeredAfterMs < 0)
        {
            triggeredAfterMs = 0;
        }

        UpdateMaxAttemptOrdinal(attemptOrdinal);

        ref var attempt = ref _attempts[attemptOrdinal - 1];
        attempt.Kind = AttemptKind.Hedge;
        attempt.HedgeDelayMsValue = delayMs;
        attempt.HedgeTriggeredAfterMsValue = triggeredAfterMs;
        attempt.HedgeTriggered = true;
    }

    public bool TryGetAttemptStartTimestamp(int attemptOrdinal, out long startTimestamp)
    {
        if (attemptOrdinal <= 0 || attemptOrdinal > _attempts.Length)
        {
            startTimestamp = 0;
            return false;
        }

        ref readonly var attempt = ref _attempts[attemptOrdinal - 1];
        startTimestamp = attempt.StartTimestamp;
        return attempt.Started;
    }

    private void UpdateMaxAttemptOrdinal(int attemptOrdinal)
    {
        while (true)
        {
            var current = Volatile.Read(ref _maxAttemptOrdinal);
            if (attemptOrdinal <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _maxAttemptOrdinal, attemptOrdinal, current) == current)
            {
                return;
            }
        }
    }

    public struct AttemptRecord
    {
        internal long StartTimestamp;
        internal bool Started;
        internal bool Completed;
        internal bool HedgeTriggered;
        internal int HedgeDelayMsValue;
        internal int HedgeTriggeredAfterMsValue;

        public AttemptKind Kind;
        public int LatencyMs;
        public OutcomeKind OutcomeKind;
        public string OutcomeCode;

        public bool IsStarted => Started;
        public bool IsCompleted => Completed;

        public bool IsHedgeTriggered => HedgeTriggered;
        public int HedgeDelayMs => HedgeDelayMsValue;
        public int HedgeTriggeredAfterMs => HedgeTriggeredAfterMsValue;
    }
}

internal readonly record struct OutcomeInfo(OutcomeKind Kind, string? Code);
