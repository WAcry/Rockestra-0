namespace Rockestra.Core;

public sealed class FlowContext
{
    private PlanMetadata _planMetadata = PlanMetadata.Empty;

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
        }
    }

    public IRockestraSink? Sink { get; init; }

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
