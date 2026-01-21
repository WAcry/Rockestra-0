namespace Rockestra.Core;

public static class ParallelSlotPlan
{
    public static Builder<TIn, TOut> Create<TIn, TOut>(string slotId, int maxConcurrency = 0) => new(slotId, maxConcurrency);

    public sealed class Builder<TIn, TOut>
    {
        private readonly string _slotId;
        private readonly int _maxConcurrency;
        private List<IParallelSlotCall<TIn, TOut>>? _calls = new();

        internal Builder(string slotId, int maxConcurrency)
        {
            ArgumentException.ThrowIfNullOrEmpty(slotId);

            if (maxConcurrency < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "MaxConcurrency must be >= 0 (0 means unset).");
            }

            _slotId = slotId;
            _maxConcurrency = maxConcurrency;
        }

        public Builder<TIn, TOut> Call<TArgs>(string callId, string moduleTypeId, TArgs args, bool enabled = true, CallPolicy policy = default)
            where TArgs : notnull
        {
            ArgumentException.ThrowIfNullOrEmpty(callId);
            ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
            ArgumentNullException.ThrowIfNull(args);

            var calls = _calls ?? throw new InvalidOperationException("This builder has already been built.");
            calls.Add(new ParallelSlotCall<TArgs, TIn, TOut>(callId, moduleTypeId, args, enabled, policy));
            return this;
        }

        public ParallelSlotPlan<TIn, TOut> Build()
        {
            var calls = _calls ?? throw new InvalidOperationException("This builder has already been built.");
            _calls = null;

            return new ParallelSlotPlan<TIn, TOut>(_slotId, _maxConcurrency, calls.ToArray());
        }
    }
}

public sealed class ParallelSlotPlan<TIn, TOut> : ISlotPlan
{
    private readonly IParallelSlotCall<TIn, TOut>[] _calls;
    private readonly int _maxConcurrency;

    internal ParallelSlotPlan(string slotId, int maxConcurrency, IParallelSlotCall<TIn, TOut>[] calls)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        ArgumentNullException.ThrowIfNull(calls);

        if (maxConcurrency < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "MaxConcurrency must be >= 0 (0 means unset).");
        }

        SlotId = slotId;
        _maxConcurrency = maxConcurrency;
        _calls = calls;
    }

    public string SlotId { get; }

    public SlotKind Kind => SlotKind.Parallel;

    public int MaxConcurrency => _maxConcurrency;

    public int CallCount => _calls.Length;

    internal ReadOnlySpan<IParallelSlotCall<TIn, TOut>> Calls => _calls;
}

internal interface IParallelSlotCall<in TIn, TOut>
{
    string CallId { get; }
    string ModuleTypeId { get; }
    bool Enabled { get; }
    CallPolicy Policy { get; }
    ValueTask<Outcome<TOut>> ExecuteAsync(string slotId, TIn input, FlowContext flow, ModuleCatalog modules, CancellationToken cancellationToken);
}

internal sealed class ParallelSlotCall<TArgs, TIn, TOut> : IParallelSlotCall<TIn, TOut>
    where TArgs : notnull
{
    private readonly string _callId;
    private readonly string _moduleTypeId;
    private readonly TArgs _args;
    private readonly bool _enabled;
    private readonly CallPolicy _policy;

    public ParallelSlotCall(string callId, string moduleTypeId, TArgs args, bool enabled, CallPolicy policy)
    {
        _callId = callId;
        _moduleTypeId = moduleTypeId;
        _args = args;
        _enabled = enabled;
        _policy = policy;
    }

    public string CallId => _callId;

    public string ModuleTypeId => _moduleTypeId;

    public bool Enabled => _enabled;

    public CallPolicy Policy => _policy;

    public ValueTask<Outcome<TOut>> ExecuteAsync(string slotId, TIn input, FlowContext flow, ModuleCatalog modules, CancellationToken cancellationToken)
    {
        var entry = modules.Get<TArgs, TIn, TOut>(_moduleTypeId);

        var ctx = new ModuleContext<TArgs, TIn>(
            slotId,
            ExecExplainNodeKind.Call,
            callId: _callId,
            moduleTypeId: _moduleTypeId,
            args: _args,
            input,
            flow,
            cancellationToken);

        return entry.ExecuteAsync(ctx);
    }
}
