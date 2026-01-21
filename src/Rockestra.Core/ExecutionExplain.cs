using System.Collections.Concurrent;

namespace Rockestra.Core;

public sealed class ExecutionExplain
{
    private readonly List<ExecExplainSlot> _slots = new(capacity: 4);
    private readonly ConcurrentDictionary<string, ExecExplainSlot> _slotById = new(StringComparer.Ordinal);
    private int _truncationCauses;

    private string _requestFlowId = string.Empty;
    private int _requestDeadlineMs;
    private readonly object _requestAttrsLock = new();
    private Dictionary<string, string?>? _requestAttrs;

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

    internal string RequestFlowId => _requestFlowId;

    internal int RequestDeadlineMs => Volatile.Read(ref _requestDeadlineMs);

    internal void SetRequestSummary(string flowId, int deadlineMs)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);

        if (deadlineMs < 0)
        {
            deadlineMs = 0;
        }

        _requestFlowId = flowId;
        Volatile.Write(ref _requestDeadlineMs, deadlineMs);
    }

    internal KeyValuePair<string, string?>[] GetRequestAttrsSnapshot()
    {
        lock (_requestAttrsLock)
        {
            if (_requestAttrs is null || _requestAttrs.Count == 0)
            {
                return Array.Empty<KeyValuePair<string, string?>>();
            }

            var snapshot = new KeyValuePair<string, string?>[_requestAttrs.Count];
            var i = 0;
            foreach (var kvp in _requestAttrs)
            {
                snapshot[i++] = kvp;
            }

            return snapshot;
        }
    }

    internal void TryRecordRequestAttr(string key, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (string.IsNullOrEmpty(value))
        {
            value = null;
        }

        lock (_requestAttrsLock)
        {
            _requestAttrs ??= new Dictionary<string, string?>(StringComparer.Ordinal);
            _requestAttrs.TryAdd(key, value);
        }
    }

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

internal enum ExecExplainTimeoutCode : byte
{
    Unset = 0,
    Timeout = 1,
    DeadlineTimeout = 2,
}

internal enum ExecExplainGateDecision : byte
{
    In = 0,
    Out = 1,
}

internal enum ExecExplainGateReason : byte
{
    NotEnabled = 0,
    AttrsMismatch = 1,
    AttrsMatch = 2,
    RolloutPercent0 = 3,
    RolloutPercent100 = 4,
    RolloutSubjectMissing = 5,
    RolloutIn = 6,
    RolloutOut = 7,
}

internal enum ExecExplainMemoDecision : byte
{
    Hit = 0,
    Miss = 1,
}

internal enum ExecExplainMemoReason : byte
{
    NotEnabled = 0,
    CompletedHit = 1,
    CompletedStore = 2,
    SingleflightFollower = 3,
    SingleflightLeader = 4,
}

internal enum ExecExplainBulkheadDecision : byte
{
    Accepted = 0,
    Rejected = 1,
}

internal enum ExecExplainBulkheadReason : byte
{
    NotEnabled = 0,
    SlotAcquired = 1,
    SlotRejected = 2,
    LimitAcquired = 3,
    LimitRejected = 4,
}

internal enum ExecExplainShadowDecision : byte
{
    Sampled = 0,
    NotSampled = 1,
}

internal enum ExecExplainShadowReason : byte
{
    NotEnabled = 0,
    SampleRate0 = 1,
    SampleRate100 = 2,
    MissingSubject = 3,
    DeterministicIn = 4,
    DeterministicOut = 5,
    Random = 6,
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

    private int _effectiveTimeoutMs;
    private int _effectiveTimeoutCode;

    private int _retryMaxAttempts = 1;
    private int _retryOn;
    private int _hedgeDelayMs;
    private int _hedgeMaxHedges;

    private int _shadowPolicyEnabled;
    private int _shadowSampleRate;
    private int _shadowTimeoutMs;
    private int _shadowCapMs;
    private int _shadowJoin;
    private int _shadowDeterministic;

    private int _gateDecision = (int)ExecExplainGateDecision.In;
    private int _gateReason = (int)ExecExplainGateReason.NotEnabled;
    private int _memoDecision = (int)ExecExplainMemoDecision.Miss;
    private int _memoReason = (int)ExecExplainMemoReason.NotEnabled;
    private int _bulkheadDecision = (int)ExecExplainBulkheadDecision.Accepted;
    private int _bulkheadReason = (int)ExecExplainBulkheadReason.NotEnabled;
    private int _shadowDecision = (int)ExecExplainShadowDecision.NotSampled;
    private int _shadowReason = (int)ExecExplainShadowReason.NotEnabled;

    private int _enabled;
    private int _latencyMs;
    private OutcomeKind _outcomeKind = OutcomeKind.Unset;
    private string? _outcomeCode;

    private int _winnerAttemptOrdinal;
    private readonly AttemptRecord[] _attempts;
    private int _maxAttemptOrdinal;
    private int _droppedAttempts;

    private ExecExplainUserEvidenceEntry[]? _userEvidenceEntries;
    private int _userEvidenceCount;
    private int _droppedUserEvidence;

    private ExecutionExplain? _nestedExecExplain;
    private int _droppedNestedExecExplain;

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

    public int EffectiveTimeoutMs => Volatile.Read(ref _effectiveTimeoutMs);

    public ExecExplainTimeoutCode EffectiveTimeoutCode
        => (ExecExplainTimeoutCode)Volatile.Read(ref _effectiveTimeoutCode);

    public int RetryMaxAttempts => Volatile.Read(ref _retryMaxAttempts);

    public RetryOn RetryOn => (RetryOn)Volatile.Read(ref _retryOn);

    public int HedgeDelayMs => Volatile.Read(ref _hedgeDelayMs);

    public int HedgeMaxHedges => Volatile.Read(ref _hedgeMaxHedges);

    public bool ShadowPolicyEnabled => Volatile.Read(ref _shadowPolicyEnabled) != 0;

    public int ShadowSampleRate => Volatile.Read(ref _shadowSampleRate);

    public int ShadowTimeoutMs => Volatile.Read(ref _shadowTimeoutMs);

    public int ShadowCapMs => Volatile.Read(ref _shadowCapMs);

    public ShadowJoinMode ShadowJoin => (ShadowJoinMode)Volatile.Read(ref _shadowJoin);

    public bool ShadowDeterministic => Volatile.Read(ref _shadowDeterministic) != 0;

    public ExecExplainGateDecision GateDecision => (ExecExplainGateDecision)Volatile.Read(ref _gateDecision);

    public ExecExplainGateReason GateReason => (ExecExplainGateReason)Volatile.Read(ref _gateReason);

    public ExecExplainMemoDecision MemoDecision => (ExecExplainMemoDecision)Volatile.Read(ref _memoDecision);

    public ExecExplainMemoReason MemoReason => (ExecExplainMemoReason)Volatile.Read(ref _memoReason);

    public ExecExplainBulkheadDecision BulkheadDecision => (ExecExplainBulkheadDecision)Volatile.Read(ref _bulkheadDecision);

    public ExecExplainBulkheadReason BulkheadReason => (ExecExplainBulkheadReason)Volatile.Read(ref _bulkheadReason);

    public ExecExplainShadowDecision ShadowDecision => (ExecExplainShadowDecision)Volatile.Read(ref _shadowDecision);

    public ExecExplainShadowReason ShadowReason => (ExecExplainShadowReason)Volatile.Read(ref _shadowReason);

    public bool Enabled => Volatile.Read(ref _enabled) != 0;

    public int LatencyMs => Volatile.Read(ref _latencyMs);

    public OutcomeKind OutcomeKind => _outcomeKind;

    public string OutcomeCode => _outcomeCode ?? string.Empty;

    public int WinnerAttemptOrdinal => Volatile.Read(ref _winnerAttemptOrdinal);

    public int DroppedAttempts => Volatile.Read(ref _droppedAttempts);

    public ReadOnlySpan<AttemptRecord> Attempts => _attempts;

    public int MaxAttemptOrdinal => Volatile.Read(ref _maxAttemptOrdinal);

    public int DroppedUserEvidence => Volatile.Read(ref _droppedUserEvidence);

    public int DroppedNestedExecExplain => Volatile.Read(ref _droppedNestedExecExplain);

    public ExecutionExplain? NestedExecExplain => Volatile.Read(ref _nestedExecExplain);

    public void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled ? 1 : 0);

    public void CapturePolicy(in CallPolicy policy)
    {
        Volatile.Write(ref _retryMaxAttempts, policy.Retry.MaxAttempts);
        Volatile.Write(ref _retryOn, (int)policy.Retry.On);
        Volatile.Write(ref _hedgeDelayMs, policy.Hedge.DelayMs);
        Volatile.Write(ref _hedgeMaxHedges, policy.Hedge.MaxHedges);

        var shadow = policy.Shadow;
        Volatile.Write(ref _shadowPolicyEnabled, shadow.IsEnabled ? 1 : 0);
        Volatile.Write(ref _shadowSampleRate, shadow.SampleRate);
        Volatile.Write(ref _shadowTimeoutMs, shadow.TimeoutMs);
        Volatile.Write(ref _shadowCapMs, shadow.CapMs);
        Volatile.Write(ref _shadowJoin, (int)shadow.Join);
        Volatile.Write(ref _shadowDeterministic, shadow.IsDeterministic ? 1 : 0);
    }

    public void TrySetEffectiveTimeout(int timeoutMs, ExecExplainTimeoutCode code)
    {
        if (timeoutMs < 0)
        {
            timeoutMs = 0;
        }

        if (code == ExecExplainTimeoutCode.Unset)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _effectiveTimeoutCode, (int)code, (int)ExecExplainTimeoutCode.Unset) != (int)ExecExplainTimeoutCode.Unset)
        {
            return;
        }

        Volatile.Write(ref _effectiveTimeoutMs, timeoutMs);
    }

    public void SetGateDecision(ExecExplainGateDecision decision, ExecExplainGateReason reason)
    {
        Volatile.Write(ref _gateDecision, (int)decision);
        Volatile.Write(ref _gateReason, (int)reason);
    }

    public void SetMemoDecision(ExecExplainMemoDecision decision, ExecExplainMemoReason reason)
    {
        Volatile.Write(ref _memoDecision, (int)decision);
        Volatile.Write(ref _memoReason, (int)reason);
    }

    public void SetBulkheadDecision(ExecExplainBulkheadDecision decision, ExecExplainBulkheadReason reason)
    {
        if (decision == ExecExplainBulkheadDecision.Rejected)
        {
            Volatile.Write(ref _bulkheadDecision, (int)decision);
            Volatile.Write(ref _bulkheadReason, (int)reason);
            return;
        }

        if (BulkheadDecision == ExecExplainBulkheadDecision.Rejected)
        {
            return;
        }

        Volatile.Write(ref _bulkheadDecision, (int)decision);
        Volatile.Write(ref _bulkheadReason, (int)reason);
    }

    public void SetShadowDecision(ExecExplainShadowDecision decision, ExecExplainShadowReason reason)
    {
        Volatile.Write(ref _shadowDecision, (int)decision);
        Volatile.Write(ref _shadowReason, (int)reason);
    }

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

    public void TryAddUserEvidence(string key, in ExecExplainUserEvidenceValue value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        var entries = Volatile.Read(ref _userEvidenceEntries);
        if (entries is null)
        {
            var created = new ExecExplainUserEvidenceEntry[ExecExplainFullDefaults.UserEvidenceEntryCap];
            entries = Interlocked.CompareExchange(ref _userEvidenceEntries, created, null) ?? created;
        }

        var index = Interlocked.Increment(ref _userEvidenceCount) - 1;
        if ((uint)index >= (uint)entries.Length)
        {
            Interlocked.Increment(ref _droppedUserEvidence);
            return;
        }

        entries[index] = new ExecExplainUserEvidenceEntry(key, value);
    }

    public bool TrySetNestedExecExplain(ExecutionExplain nestedExplain)
    {
        ArgumentNullException.ThrowIfNull(nestedExplain);

        var existing = Interlocked.CompareExchange(ref _nestedExecExplain, nestedExplain, null);
        if (existing is not null)
        {
            Interlocked.Increment(ref _droppedNestedExecExplain);
            return false;
        }

        return true;
    }

    public ExecExplainUserEvidenceEntry[] GetUserEvidenceSnapshot(out int dropped)
    {
        dropped = DroppedUserEvidence;

        var entries = Volatile.Read(ref _userEvidenceEntries);
        if (entries is null)
        {
            return Array.Empty<ExecExplainUserEvidenceEntry>();
        }

        var count = Volatile.Read(ref _userEvidenceCount);
        if (count <= 0)
        {
            return Array.Empty<ExecExplainUserEvidenceEntry>();
        }

        count = Math.Min(count, entries.Length);

        var snapshot = new ExecExplainUserEvidenceEntry[count];
        Array.Copy(entries, snapshot, count);
        return snapshot;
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
