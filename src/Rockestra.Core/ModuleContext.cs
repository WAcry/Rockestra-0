namespace Rockestra.Core;

public readonly struct ModuleContext<TArgs, TIn>
{
    private readonly CancellationToken _cancellationToken;

    public ModuleContext(
        string callId,
        string moduleTypeId,
        TArgs args,
        TIn input,
        FlowContext flow)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
        ArgumentNullException.ThrowIfNull(flow);

        if (args is null)
        {
            throw new ArgumentNullException(nameof(args));
        }

        CallId = callId;
        ModuleTypeId = moduleTypeId;
        Args = args;
        Input = input;
        Flow = flow;
        _cancellationToken = flow.CancellationToken;
    }

    public ModuleContext(
        string callId,
        string moduleTypeId,
        TArgs args,
        TIn input,
        FlowContext flow,
        CancellationToken cancellationToken)
        : this(callId, moduleTypeId, args, input, flow)
    {
        _cancellationToken = cancellationToken;
    }

    public string CallId { get; }

    public string ModuleTypeId { get; }

    public TArgs Args { get; }

    public TIn Input { get; }

    public FlowContext Flow { get; }

    public IServiceProvider Services => Flow.Services;

    public CancellationToken CancellationToken => _cancellationToken;

    public DateTimeOffset Deadline => Flow.Deadline;

    public TimeProvider TimeProvider => Flow.TimeProvider;

    public IRockestraSink? Sink => Flow.Sink;
}
