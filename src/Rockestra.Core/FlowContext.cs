namespace Rockestra.Core;

public sealed class FlowContext
{
    public FlowContext(
        IServiceProvider services,
        CancellationToken cancellationToken,
        DateTimeOffset deadline)
        : this(services, cancellationToken, deadline, TimeProvider.System)
    {
    }

    public FlowContext(
        IServiceProvider services,
        CancellationToken cancellationToken,
        DateTimeOffset deadline,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (deadline == default)
        {
            throw new ArgumentException("Deadline must be non-default.", nameof(deadline));
        }

        Services = services;
        CancellationToken = cancellationToken;
        Deadline = deadline;
        TimeProvider = timeProvider;
    }

    public IServiceProvider Services { get; }

    public CancellationToken CancellationToken { get; }

    public DateTimeOffset Deadline { get; }

    public TimeProvider TimeProvider { get; }
}

