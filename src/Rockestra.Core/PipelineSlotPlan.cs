namespace Rockestra.Core;

public static class PipelineSlotPlan
{
    public static Builder<TStart, TStart> Create<TStart>(string slotId)
        => new(slotId, stepCount: 0, executor: static (input, _, _) => new ValueTask<Outcome<TStart>>(Outcome<TStart>.Ok(input)));

    public readonly struct Builder<TStart, TCurrent>
    {
        private readonly string _slotId;
        private readonly int _stepCount;
        private readonly PipelineExecutor<TStart, TCurrent> _executor;

        internal Builder(string slotId, int stepCount, PipelineExecutor<TStart, TCurrent> executor)
        {
            ArgumentException.ThrowIfNullOrEmpty(slotId);

            if (stepCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stepCount), stepCount, "Step count must be non-negative.");
            }

            ArgumentNullException.ThrowIfNull(executor);

            _slotId = slotId;
            _stepCount = stepCount;
            _executor = executor;
        }

        public Builder<TStart, TNext> Step<TArgs, TNext>(string stepId, string moduleTypeId, TArgs args)
            where TArgs : notnull
        {
            ArgumentException.ThrowIfNullOrEmpty(stepId);
            ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
            ArgumentNullException.ThrowIfNull(args);

            var prev = _executor;

            return new Builder<TStart, TNext>(
                _slotId,
                _stepCount + 1,
                (input, flow, modules) => ExecuteRequiredAsync<TStart, TCurrent, TArgs, TNext>(
                    prev,
                    stepId,
                    moduleTypeId,
                    args,
                    input,
                    flow,
                    modules));
        }

        public Builder<TStart, TCurrent> Step<TArgs>(string stepId, string moduleTypeId, TArgs args)
            where TArgs : notnull
            => Step<TArgs, TCurrent>(stepId, moduleTypeId, args);

        public Builder<TStart, TCurrent> OptionalStep<TArgs>(string stepId, string moduleTypeId, TArgs args, bool enabled = true)
            where TArgs : notnull
        {
            ArgumentException.ThrowIfNullOrEmpty(stepId);
            ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
            ArgumentNullException.ThrowIfNull(args);

            var prev = _executor;

            return new Builder<TStart, TCurrent>(
                _slotId,
                _stepCount + 1,
                (input, flow, modules) => ExecuteOptionalAsync(prev, stepId, moduleTypeId, args, enabled, input, flow, modules));
        }

        public PipelineSlotPlan<TStart, TCurrent> Build()
            => new(_slotId, _stepCount, _executor);
    }

    private static ValueTask<Outcome<TNext>> ExecuteRequiredAsync<TStart, TCurrent, TArgs, TNext>(
        PipelineExecutor<TStart, TCurrent> prev,
        string stepId,
        string moduleTypeId,
        TArgs args,
        TStart input,
        FlowContext flow,
        ModuleCatalog modules)
        where TArgs : notnull
    {
        var prevTask = prev(input, flow, modules);

        if (prevTask.IsCompletedSuccessfully)
        {
            var prevOutcome = prevTask.Result;
            if (!prevOutcome.IsOk)
            {
                return new ValueTask<Outcome<TNext>>(OutcomeMapper.Propagate<TCurrent, TNext>(prevOutcome));
            }

            return ExecuteStepAsync<TArgs, TCurrent, TNext>(stepId, moduleTypeId, args, prevOutcome.Value, flow, modules);
        }

        return AwaitPrevAndExecuteAsync(prevTask, stepId, moduleTypeId, args, flow, modules);

        static async ValueTask<Outcome<TNext>> AwaitPrevAndExecuteAsync(
            ValueTask<Outcome<TCurrent>> prevTask,
            string stepId,
            string moduleTypeId,
            TArgs args,
            FlowContext flow,
            ModuleCatalog modules)
        {
            var prevOutcome = await prevTask.ConfigureAwait(false);
            if (!prevOutcome.IsOk)
            {
                return OutcomeMapper.Propagate<TCurrent, TNext>(prevOutcome);
            }

            return await ExecuteStepAsync<TArgs, TCurrent, TNext>(stepId, moduleTypeId, args, prevOutcome.Value, flow, modules)
                .ConfigureAwait(false);
        }
    }

    private static ValueTask<Outcome<TCurrent>> ExecuteOptionalAsync<TStart, TCurrent, TArgs>(
        PipelineExecutor<TStart, TCurrent> prev,
        string stepId,
        string moduleTypeId,
        TArgs args,
        bool enabled,
        TStart input,
        FlowContext flow,
        ModuleCatalog modules)
        where TArgs : notnull
    {
        var prevTask = prev(input, flow, modules);

        if (prevTask.IsCompletedSuccessfully)
        {
            var prevOutcome = prevTask.Result;
            if (!prevOutcome.IsOk || !enabled)
            {
                return new ValueTask<Outcome<TCurrent>>(prevOutcome);
            }

            return ExecuteStepAsync<TArgs, TCurrent, TCurrent>(stepId, moduleTypeId, args, prevOutcome.Value, flow, modules);
        }

        return AwaitPrevAndExecuteAsync(prevTask, enabled, stepId, moduleTypeId, args, flow, modules);

        static async ValueTask<Outcome<TCurrent>> AwaitPrevAndExecuteAsync(
            ValueTask<Outcome<TCurrent>> prevTask,
            bool enabled,
            string stepId,
            string moduleTypeId,
            TArgs args,
            FlowContext flow,
            ModuleCatalog modules)
        {
            var prevOutcome = await prevTask.ConfigureAwait(false);
            if (!prevOutcome.IsOk || !enabled)
            {
                return prevOutcome;
            }

            return await ExecuteStepAsync<TArgs, TCurrent, TCurrent>(stepId, moduleTypeId, args, prevOutcome.Value, flow, modules)
                .ConfigureAwait(false);
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteStepAsync<TArgs, TIn, TOut>(
        string stepId,
        string moduleTypeId,
        TArgs args,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules)
        where TArgs : notnull
    {
        var entry = modules.Get<TArgs, TIn, TOut>(moduleTypeId);

        var ctx = new ModuleContext<TArgs, TIn>(
            callId: stepId,
            moduleTypeId,
            args,
            input,
            flow);

        return entry.ExecuteAsync(ctx);
    }
}

public sealed class PipelineSlotPlan<TStart, TEnd> : ISlotPlan
{
    private readonly PipelineExecutor<TStart, TEnd> _executor;

    internal PipelineSlotPlan(string slotId, int stepCount, PipelineExecutor<TStart, TEnd> executor)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);

        if (stepCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stepCount), stepCount, "Step count must be non-negative.");
        }

        ArgumentNullException.ThrowIfNull(executor);

        SlotId = slotId;
        StepCount = stepCount;
        _executor = executor;
    }

    public string SlotId { get; }

    public SlotKind Kind => SlotKind.Pipeline;

    public int StepCount { get; }

    internal ValueTask<Outcome<TEnd>> ExecuteAsync(TStart input, FlowContext flow, ModuleCatalog modules)
        => _executor(input, flow, modules);
}

public delegate ValueTask<Outcome<TOut>> PipelineExecutor<in TIn, TOut>(TIn input, FlowContext flow, ModuleCatalog modules);

internal static class OutcomeMapper
{
    public static Outcome<TOut> Propagate<TIn, TOut>(Outcome<TIn> nonOk)
    {
        if (nonOk.IsOk)
        {
            throw new ArgumentException("Outcome must be non-Ok.", nameof(nonOk));
        }

        return nonOk.Kind switch
        {
            OutcomeKind.Fail => Outcome<TOut>.Fail(nonOk.Code),
            OutcomeKind.Timeout => Outcome<TOut>.Timeout(nonOk.Code),
            OutcomeKind.Rejected => Outcome<TOut>.Rejected(nonOk.Code),
            OutcomeKind.Skipped => Outcome<TOut>.Skipped(nonOk.Code),
            OutcomeKind.Canceled => Outcome<TOut>.Canceled(nonOk.Code),
            OutcomeKind.Unset => throw new InvalidOperationException("Cannot propagate an Unset outcome."),
            _ => throw new InvalidOperationException($"Unsupported OutcomeKind='{nonOk.Kind}'."),
        };
    }
}
