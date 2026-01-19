namespace Rockestra.Core;

public sealed class FlowContext
{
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

    public IRockestraSink? Sink { get; init; }

    private sealed class EmptySlotPlanProvider : ISlotPlanProvider
    {
        public static readonly EmptySlotPlanProvider Instance = new();

        public ISlotPlan Get(string flowId, string slotId)
            => throw new NotSupportedException("Slot execution requires an ISlotPlanProvider.");
    }
}
