namespace Rockestra.Core;

public static class ParallelSlotPlan
{
    public static Builder<TIn, TOut> Create<TIn, TOut>(string slotId) => new(slotId);

    public sealed class Builder<TIn, TOut>
    {
        private readonly string _slotId;
        private List<IParallelSlotCall<TIn, TOut>>? _calls = new();

        internal Builder(string slotId)
        {
            ArgumentException.ThrowIfNullOrEmpty(slotId);
            _slotId = slotId;
        }

        public Builder<TIn, TOut> Call<TArgs>(string callId, string moduleTypeId, TArgs args, bool enabled = true)
            where TArgs : notnull
        {
            ArgumentException.ThrowIfNullOrEmpty(callId);
            ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
            ArgumentNullException.ThrowIfNull(args);

            var calls = _calls ?? throw new InvalidOperationException("This builder has already been built.");
            calls.Add(new ParallelSlotCall<TArgs, TIn, TOut>(callId, moduleTypeId, args, enabled));
            return this;
        }

        public ParallelSlotPlan<TIn, TOut> Build()
        {
            var calls = _calls ?? throw new InvalidOperationException("This builder has already been built.");
            _calls = null;

            return new ParallelSlotPlan<TIn, TOut>(_slotId, calls.ToArray());
        }
    }
}

public sealed class ParallelSlotPlan<TIn, TOut> : ISlotPlan
{
    private readonly IParallelSlotCall<TIn, TOut>[] _calls;

    internal ParallelSlotPlan(string slotId, IParallelSlotCall<TIn, TOut>[] calls)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        ArgumentNullException.ThrowIfNull(calls);

        SlotId = slotId;
        _calls = calls;
    }

    public string SlotId { get; }

    public SlotKind Kind => SlotKind.Parallel;

    public int CallCount => _calls.Length;

    internal ReadOnlySpan<IParallelSlotCall<TIn, TOut>> Calls => _calls;
}

internal interface IParallelSlotCall<in TIn, TOut>
{
    string CallId { get; }
    string ModuleTypeId { get; }
    bool Enabled { get; }
    ValueTask<Outcome<TOut>> ExecuteAsync(TIn input, FlowContext flow, ModuleCatalog modules);
}

internal sealed class ParallelSlotCall<TArgs, TIn, TOut> : IParallelSlotCall<TIn, TOut>
    where TArgs : notnull
{
    private readonly string _callId;
    private readonly string _moduleTypeId;
    private readonly TArgs _args;
    private readonly bool _enabled;

    public ParallelSlotCall(string callId, string moduleTypeId, TArgs args, bool enabled)
    {
        _callId = callId;
        _moduleTypeId = moduleTypeId;
        _args = args;
        _enabled = enabled;
    }

    public string CallId => _callId;

    public string ModuleTypeId => _moduleTypeId;

    public bool Enabled => _enabled;

    public ValueTask<Outcome<TOut>> ExecuteAsync(TIn input, FlowContext flow, ModuleCatalog modules)
    {
        var entry = modules.Get<TArgs, TIn, TOut>(_moduleTypeId);

        var ctx = new ModuleContext<TArgs, TIn>(
            callId: _callId,
            moduleTypeId: _moduleTypeId,
            args: _args,
            input,
            flow);

        return entry.ExecuteAsync(ctx);
    }
}
