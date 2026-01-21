namespace Rockestra.Core;

public readonly struct ModuleContext<TArgs, TIn>
{
    private readonly CancellationToken _cancellationToken;
    private readonly string _slotId;
    private readonly ExecExplainNodeKind _execExplainNodeKind;

    public ModuleContext(
        string callId,
        string moduleTypeId,
        TArgs args,
        TIn input,
        FlowContext flow)
        : this(
            slotId: string.Empty,
            execExplainNodeKind: ExecExplainNodeKind.Call,
            callId,
            moduleTypeId,
            args,
            input,
            flow,
            cancellationToken: flow.CancellationToken)
    {
    }

    public ModuleContext(
        string callId,
        string moduleTypeId,
        TArgs args,
        TIn input,
        FlowContext flow,
        CancellationToken cancellationToken)
        : this(
            slotId: string.Empty,
            execExplainNodeKind: ExecExplainNodeKind.Call,
            callId,
            moduleTypeId,
            args,
            input,
            flow,
            cancellationToken)
    {
    }

    internal ModuleContext(
        string slotId,
        ExecExplainNodeKind execExplainNodeKind,
        string callId,
        string moduleTypeId,
        TArgs args,
        TIn input,
        FlowContext flow,
        CancellationToken cancellationToken)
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
        _cancellationToken = cancellationToken;

        _slotId = slotId;
        _execExplainNodeKind = execExplainNodeKind;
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

    public UserEvidenceBuffer UserEvidence => new(Flow, _slotId, CallId, _execExplainNodeKind);

    public bool TryAttachNestedExecExplain(ExecutionExplain nestedExplain)
    {
        ArgumentNullException.ThrowIfNull(nestedExplain);

        var sink = Flow.ExecExplainSink;
        if (sink is null)
        {
            return false;
        }

        return sink.TrySetNestedExecExplain(_slotId, CallId, _execExplainNodeKind, nestedExplain);
    }
}
