namespace Rockestra.Core;

public sealed class FlowContext
{
    private PlanMetadata _planMetadata = PlanMetadata.Empty;
    private IRockestraSink? _sink;
    private ExecExplainSink? _execExplainSink;
    private ExecutionExplain? _execExplain;

    public FlowContext(
        IServiceProvider services,
        CancellationToken cancellationToken,
        DateTimeOffset deadline)
        : this(services, cancellationToken, deadline, TimeProvider.System, EmptySlotPlanProvider.Instance)
    {
    }

    public FlowContext(
        IServiceProvider services,
        CancellationToken cancellationToken,
        DateTimeOffset deadline,
        TimeProvider timeProvider)
        : this(services, cancellationToken, deadline, timeProvider, EmptySlotPlanProvider.Instance)
    {
    }

    public FlowContext(
        IServiceProvider services,
        CancellationToken cancellationToken,
        DateTimeOffset deadline,
        TimeProvider timeProvider,
        ISlotPlanProvider slotPlans)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(slotPlans);

        if (deadline == default)
        {
            throw new ArgumentException("Deadline must be non-default.", nameof(deadline));
        }

        Services = services;
        CancellationToken = cancellationToken;
        Deadline = deadline;
        TimeProvider = timeProvider;
        SlotPlans = slotPlans;
    }

    public IServiceProvider Services { get; }

    public CancellationToken CancellationToken { get; }

    public DateTimeOffset Deadline { get; }

    public TimeProvider TimeProvider { get; }

    public ISlotPlanProvider SlotPlans { get; }

    public PlanMetadata PlanMetadata
    {
        get => _planMetadata;
        init
        {
            ValidatePlanMetadata(value);
            _planMetadata = value;
            _execExplainSink?.SetPlanMetadata(in value);
        }
    }

    public IRockestraSink? Sink
    {
        get => _sink;
        init
        {
            _sink = value;
            _execExplainSink = ExecExplainSink.TryGetFrom(value);
        }
    }

    internal ExecExplainSink? ExecExplainSink => _execExplainSink;

    public bool TryEnableExecExplainDeterministicSampling(ExplainLevel requestedLevel, int sampleRate, string hashAttr, string salt)
    {
        if (requestedLevel == ExplainLevel.None)
        {
            return false;
        }

        if ((uint)sampleRate > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "SampleRate must be in [0, 100].");
        }

        ArgumentException.ThrowIfNullOrEmpty(hashAttr);
        ArgumentException.ThrowIfNullOrEmpty(salt);

        if (sampleRate == 0)
        {
            return false;
        }

        var attrs = FlowAttributesProvider.Get(this);
        if (!attrs.TryGet(hashAttr, out var subject) || string.IsNullOrEmpty(subject))
        {
            return false;
        }

        var sampled = sampleRate == 100 || RolloutHash.ComputeBucket100(salt, subject) < sampleRate;
        if (!sampled)
        {
            return false;
        }

        var effectiveLevel = requestedLevel;
        if (effectiveLevel > ExplainLevel.Basic)
        {
            var activity = System.Diagnostics.Activity.Current;
            if (activity is not null && (!activity.Recorded || !activity.IsAllDataRequested))
            {
                effectiveLevel = ExplainLevel.Basic;
            }
        }

        EnableExecExplain(effectiveLevel);
        return true;
    }

    public void EnableExecExplain(ExplainLevel level)
        => EnableExecExplain(level, entryCaps: default);

    public void EnableExecExplain(ExplainLevel level, ExecExplainEntryCaps entryCaps)
    {
        if (level == ExplainLevel.None)
        {
            return;
        }

        if (_execExplain is not null)
        {
            if (level > _execExplain.Level)
            {
                _execExplain.Level = level;
            }

            return;
        }

        var explain = new ExecutionExplain(level, maxAttemptsPerNode: ExecExplainSinkDefaults.MaxAttemptsPerNode);
        ExecExplainSink.InitializeTraceIds(explain);

        var sink = new ExecExplainSink(explain, TimeProvider, entryCaps);
        sink.SetPlanMetadata(in _planMetadata);

        _execExplain = explain;
        _execExplainSink = sink;

        _sink = _sink is null ? sink : new MultiplexSink(_sink, sink);
    }

    public bool TryGetExecExplain(out ExecutionExplain explain)
    {
        if (_execExplain is not null)
        {
            explain = _execExplain;
            return true;
        }

        explain = null!;
        return false;
    }

    private static void ValidatePlanMetadata(in PlanMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata.PlanId, $"{nameof(metadata)}.{nameof(PlanMetadata.PlanId)}");
        ArgumentNullException.ThrowIfNull(metadata.ArtifactHash, $"{nameof(metadata)}.{nameof(PlanMetadata.ArtifactHash)}");
        ArgumentNullException.ThrowIfNull(metadata.BlueprintVersion, $"{nameof(metadata)}.{nameof(PlanMetadata.BlueprintVersion)}");
        ArgumentNullException.ThrowIfNull(metadata.EngineVersion, $"{nameof(metadata)}.{nameof(PlanMetadata.EngineVersion)}");

        if (metadata.PlanId.Length == 0)
        {
            throw new ArgumentException("PlanId must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.PlanId)}");
        }

        if (metadata.ArtifactHash.Length == 0)
        {
            throw new ArgumentException("ArtifactHash must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.ArtifactHash)}");
        }

        if (metadata.BlueprintVersion.Length == 0)
        {
            throw new ArgumentException("BlueprintVersion must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.BlueprintVersion)}");
        }

        if (metadata.EngineVersion.Length == 0)
        {
            throw new ArgumentException("EngineVersion must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.EngineVersion)}");
        }
    }

    private sealed class EmptySlotPlanProvider : ISlotPlanProvider
    {
        public static readonly EmptySlotPlanProvider Instance = new();

        public ISlotPlan Get(string flowId, string slotId)
            => throw new NotSupportedException("Slot execution requires an ISlotPlanProvider.");
    }
}
