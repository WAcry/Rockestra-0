namespace Rockestra.Core;

public readonly struct SlotBuilder
{
    private readonly string _flowId;
    private readonly string _slotId;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;

    internal SlotBuilder(string flowId, string slotId, FlowContext flow, ModuleCatalog modules)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(modules);

        _flowId = flowId;
        _slotId = slotId;
        _flow = flow;
        _modules = modules;
    }

    public ParallelSlotInvoker<TIn, TOut> Parallel<TIn, TOut>(SlotGuardrails? guardrails = null)
        => new(_flowId, _slotId, guardrails, _flow, _modules);

    public PipelineSlotInvoker<TStart, TEnd> Pipeline<TStart, TEnd>(SlotGuardrails? guardrails = null)
        => new(_flowId, _slotId, guardrails, _flow, _modules);

    public PipelineSlotInvoker<T, T> Pipeline<T>(SlotGuardrails? guardrails = null)
        => Pipeline<T, T>(guardrails);
}

public readonly struct ParallelSlotInvoker<TIn, TOut>
{
    private readonly string _flowId;
    private readonly string _slotId;
    private readonly SlotGuardrails? _guardrails;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;

    internal ParallelSlotInvoker(
        string flowId,
        string slotId,
        SlotGuardrails? guardrails,
        FlowContext flow,
        ModuleCatalog modules)
    {
        _flowId = flowId;
        _slotId = slotId;
        _guardrails = guardrails;
        _flow = flow;
        _modules = modules;

        guardrails?.EnsureShape(SlotShape.Parallel<TIn, TOut>());
    }

    public ValueTask<CallOutcome<TOut>[]> Invoke(TIn input)
    {
        var plan = _flow.SlotPlans.Get(_flowId, _slotId) as ParallelSlotPlan<TIn, TOut>
            ?? throw new InvalidOperationException(
                $"Slot plan type mismatch. flow_id='{_flowId}', slot_id='{_slotId}', expected='parallel<{typeof(TIn).Name},{typeof(TOut).Name}>'.");

        _guardrails?.EnsureMaxCallsHard(plan.CallCount);

        var calls = plan.Calls;
        var results = new CallOutcome<TOut>[calls.Length];
        if (calls.Length == 0)
        {
            return new ValueTask<CallOutcome<TOut>[]>(results);
        }

        ValueTask[]? pending = null;
        var pendingCount = 0;
        var time = _flow.TimeProvider;

        for (var i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            if (!call.Enabled)
            {
                results[i] = new CallOutcome<TOut>(
                    call.CallId,
                    call.ModuleTypeId,
                    latencyMs: 0,
                    Outcome<TOut>.Skipped("disabled"));
                continue;
            }

            var startTimestamp = time.GetTimestamp();
            var outcomeTask = call.ExecuteAsync(input, _flow, _modules);
            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                results[i] = new CallOutcome<TOut>(
                    call.CallId,
                    call.ModuleTypeId,
                    latencyMs: (int)time.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    outcome);
                continue;
            }

            pending ??= new ValueTask[calls.Length];
            pending[pendingCount++] = AwaitAndSetAsync(
                results,
                index: i,
                call.CallId,
                call.ModuleTypeId,
                startTimestamp,
                outcomeTask,
                time);
        }

        if (pendingCount == 0)
        {
            return new ValueTask<CallOutcome<TOut>[]>(results);
        }

        return AwaitPendingAsync(results, pending!, pendingCount);

        static async ValueTask AwaitAndSetAsync(
            CallOutcome<TOut>[] results,
            int index,
            string callId,
            string moduleTypeId,
            long startTimestamp,
            ValueTask<Outcome<TOut>> outcomeTask,
            TimeProvider time)
        {
            var outcome = await outcomeTask.ConfigureAwait(false);
            results[index] = new CallOutcome<TOut>(
                callId,
                moduleTypeId,
                latencyMs: (int)time.GetElapsedTime(startTimestamp).TotalMilliseconds,
                outcome);
        }

        static async ValueTask<CallOutcome<TOut>[]> AwaitPendingAsync(
            CallOutcome<TOut>[] results,
            ValueTask[] pending,
            int pendingCount)
        {
            for (var i = 0; i < pendingCount; i++)
            {
                await pending[i].ConfigureAwait(false);
            }

            return results;
        }
    }
}

public readonly struct PipelineSlotInvoker<TStart, TEnd>
{
    private readonly string _flowId;
    private readonly string _slotId;
    private readonly SlotGuardrails? _guardrails;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;

    internal PipelineSlotInvoker(
        string flowId,
        string slotId,
        SlotGuardrails? guardrails,
        FlowContext flow,
        ModuleCatalog modules)
    {
        _flowId = flowId;
        _slotId = slotId;
        _guardrails = guardrails;
        _flow = flow;
        _modules = modules;

        guardrails?.EnsureShape(SlotShape.Pipeline<TStart, TEnd>());
    }

    public ValueTask<Outcome<TEnd>> Invoke(TStart input)
    {
        var plan = _flow.SlotPlans.Get(_flowId, _slotId) as PipelineSlotPlan<TStart, TEnd>
            ?? throw new InvalidOperationException(
                $"Slot plan type mismatch. flow_id='{_flowId}', slot_id='{_slotId}', expected='pipeline<{typeof(TStart).Name},{typeof(TEnd).Name}>'.");

        _guardrails?.EnsureMaxCallsHard(plan.StepCount);

        return plan.ExecuteAsync(input, _flow, _modules);
    }
}
