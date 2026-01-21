namespace Rockestra.Core;

using System.Diagnostics;

public static class PipelineSlotPlan
{
    public static Builder<TStart, TStart> Create<TStart>(string slotId, int maxConcurrency = 0)
        => new(
            slotId,
            maxConcurrency,
            stepCount: 0,
            executor: static (_, input, _, _, _) => new ValueTask<Outcome<TStart>>(Outcome<TStart>.Ok(input)),
            stepsTail: null);

    public readonly struct Builder<TStart, TCurrent>
    {
        private readonly string _slotId;
        private readonly int _maxConcurrency;
        private readonly int _stepCount;
        private readonly PipelineExecutor<TStart, TCurrent> _executor;
        private readonly StepInfoNode? _stepsTail;

        internal Builder(
            string slotId,
            int maxConcurrency,
            int stepCount,
            PipelineExecutor<TStart, TCurrent> executor,
            StepInfoNode? stepsTail)
        {
            ArgumentException.ThrowIfNullOrEmpty(slotId);

            if (maxConcurrency < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "MaxConcurrency must be >= 0 (0 means unset).");
            }

            if (stepCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stepCount), stepCount, "Step count must be non-negative.");
            }

            ArgumentNullException.ThrowIfNull(executor);

            _slotId = slotId;
            _maxConcurrency = maxConcurrency;
            _stepCount = stepCount;
            _executor = executor;
            _stepsTail = stepsTail;
        }

        public Builder<TStart, TNext> Step<TArgs, TNext>(string stepId, string moduleTypeId, TArgs args, CallPolicy policy = default)
            where TArgs : notnull
        {
            ArgumentException.ThrowIfNullOrEmpty(stepId);
            ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
            ArgumentNullException.ThrowIfNull(args);

            var prev = _executor;
            var slotId = _slotId;
            var slotMaxConcurrency = _maxConcurrency;
            var stepsTail = _stepsTail;

            return new Builder<TStart, TNext>(
                slotId,
                slotMaxConcurrency,
                _stepCount + 1,
                (flowId, input, flow, modules, exec) => ExecuteRequiredAsync<TStart, TCurrent, TArgs, TNext>(
                    prev,
                    flowId,
                    slotId,
                    slotMaxConcurrency,
                    stepId,
                    moduleTypeId,
                    args,
                    policy,
                    input,
                    flow,
                    modules,
                    exec),
                new StepInfoNode(
                    stepsTail,
                    new PipelineStepInfo(stepId, moduleTypeId, policy, isOptional: false, defaultEnabled: true)));
        }

        public Builder<TStart, TCurrent> Step<TArgs>(string stepId, string moduleTypeId, TArgs args, CallPolicy policy = default)
            where TArgs : notnull
            => Step<TArgs, TCurrent>(stepId, moduleTypeId, args, policy);

        public Builder<TStart, TCurrent> OptionalStep<TArgs>(string stepId, string moduleTypeId, TArgs args, bool enabled = true, CallPolicy policy = default)
            where TArgs : notnull
        {
            ArgumentException.ThrowIfNullOrEmpty(stepId);
            ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
            ArgumentNullException.ThrowIfNull(args);

            var prev = _executor;
            var slotId = _slotId;
            var slotMaxConcurrency = _maxConcurrency;
            var stepsTail = _stepsTail;

            return new Builder<TStart, TCurrent>(
                slotId,
                slotMaxConcurrency,
                _stepCount + 1,
                (flowId, input, flow, modules, exec) => ExecuteOptionalAsync(
                    prev,
                    flowId,
                    slotId,
                    slotMaxConcurrency,
                    stepId,
                    moduleTypeId,
                    args,
                    enabled,
                    policy,
                    input,
                    flow,
                    modules,
                    exec),
                new StepInfoNode(
                    stepsTail,
                    new PipelineStepInfo(stepId, moduleTypeId, policy, isOptional: true, defaultEnabled: enabled)));
        }

        public PipelineSlotPlan<TStart, TCurrent> Build()
            => new(_slotId, _executor, _maxConcurrency, BuildSteps());

        private PipelineStepInfo[] BuildSteps()
        {
            if (_stepCount == 0)
            {
                return Array.Empty<PipelineStepInfo>();
            }

            var steps = new PipelineStepInfo[_stepCount];

            var node = _stepsTail;
            for (var i = _stepCount - 1; i >= 0; i--)
            {
                if (node is null)
                {
                    throw new InvalidOperationException("Step metadata count mismatch.");
                }

                steps[i] = node.Info;
                node = node.Prev;
            }

            if (node is not null)
            {
                throw new InvalidOperationException("Step metadata count mismatch.");
            }

            return steps;
        }
    }

    internal sealed class StepInfoNode
    {
        public readonly StepInfoNode? Prev;
        public readonly PipelineStepInfo Info;

        public StepInfoNode(StepInfoNode? prev, PipelineStepInfo info)
        {
            Prev = prev;
            Info = info;
        }
    }

    private static ValueTask<Outcome<TNext>> ExecuteRequiredAsync<TStart, TCurrent, TArgs, TNext>(
        PipelineExecutor<TStart, TCurrent> prev,
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        TStart input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec)
        where TArgs : notnull
    {
        var prevTask = prev(flowId, input, flow, modules, exec);

        if (prevTask.IsCompletedSuccessfully)
        {
            var prevOutcome = prevTask.Result;
            if (!prevOutcome.IsOk)
            {
                flow.ExecExplainSink?.RecordPipelineStepResult(
                    slotId,
                    stepId,
                    latencyMs: 0,
                    new OutcomeInfo(OutcomeKind.Skipped, OutcomeCodes.Skipped));
                return new ValueTask<Outcome<TNext>>(OutcomeMapper.Propagate<TCurrent, TNext>(prevOutcome));
            }

            var execExplain = flow.ExecExplainSink;
            var startTimestamp = execExplain is null ? 0 : flow.TimeProvider.GetTimestamp();

            return ExecuteStepAsync<TArgs, TCurrent, TNext>(
                flowId,
                slotId,
                slotMaxConcurrency,
                stepId,
                moduleTypeId,
                args,
                policy,
                prevOutcome.Kind,
                prevOutcome.Value,
                flow,
                modules,
                exec)
                .RecordPipelineStepResultOnCompletion(execExplain, flow.TimeProvider, startTimestamp, slotId, stepId);
        }

        return AwaitPrevAndExecuteAsync(prevTask, flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, flow, modules, exec);

        static async ValueTask<Outcome<TNext>> AwaitPrevAndExecuteAsync(
            ValueTask<Outcome<TCurrent>> prevTask,
            string flowId,
            string slotId,
            int slotMaxConcurrency,
            string stepId,
            string moduleTypeId,
            TArgs args,
            CallPolicy policy,
            FlowContext flow,
            ModuleCatalog modules,
            FlowExecution exec)
        {
            var prevOutcome = await prevTask.ConfigureAwait(false);
            if (!prevOutcome.IsOk)
            {
                flow.ExecExplainSink?.RecordPipelineStepResult(
                    slotId,
                    stepId,
                    latencyMs: 0,
                    new OutcomeInfo(OutcomeKind.Skipped, OutcomeCodes.Skipped));
                return OutcomeMapper.Propagate<TCurrent, TNext>(prevOutcome);
            }

            var execExplain = flow.ExecExplainSink;
            var startTimestamp = execExplain is null ? 0 : flow.TimeProvider.GetTimestamp();

            return await ExecuteStepAsync<TArgs, TCurrent, TNext>(
                    flowId,
                    slotId,
                    slotMaxConcurrency,
                    stepId,
                    moduleTypeId,
                    args,
                    policy,
                    prevOutcome.Kind,
                    prevOutcome.Value,
                    flow,
                    modules,
                    exec)
                .RecordPipelineStepResultOnCompletion(execExplain, flow.TimeProvider, startTimestamp, slotId, stepId)
                .ConfigureAwait(false);
        }
    }

    private static ValueTask<Outcome<TCurrent>> ExecuteOptionalAsync<TStart, TCurrent, TArgs>(
        PipelineExecutor<TStart, TCurrent> prev,
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        bool enabled,
        CallPolicy policy,
        TStart input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec)
        where TArgs : notnull
    {
        var prevTask = prev(flowId, input, flow, modules, exec);

        if (prevTask.IsCompletedSuccessfully)
        {
            var prevOutcome = prevTask.Result;
            if (!prevOutcome.IsOk || !enabled)
            {
                flow.ExecExplainSink?.RecordPipelineStepResult(
                    slotId,
                    stepId,
                    latencyMs: 0,
                    new OutcomeInfo(OutcomeKind.Skipped, enabled ? OutcomeCodes.Skipped : OutcomeCodes.Disabled));
                if (!enabled)
                {
                    EmitDisabledStepTelemetry(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, policy, flow, modules, exec);
                }
                return new ValueTask<Outcome<TCurrent>>(prevOutcome);
            }

            var execExplain = flow.ExecExplainSink;
            var startTimestamp = execExplain is null ? 0 : flow.TimeProvider.GetTimestamp();

            return ExecuteStepAsync<TArgs, TCurrent, TCurrent>(
                flowId,
                slotId,
                slotMaxConcurrency,
                stepId,
                moduleTypeId,
                args,
                policy,
                prevOutcome.Kind,
                prevOutcome.Value,
                flow,
                modules,
                exec)
                .RecordPipelineStepResultOnCompletion(execExplain, flow.TimeProvider, startTimestamp, slotId, stepId);
        }

        return AwaitPrevAndExecuteAsync(prevTask, enabled, flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, flow, modules, exec);

        static async ValueTask<Outcome<TCurrent>> AwaitPrevAndExecuteAsync(
            ValueTask<Outcome<TCurrent>> prevTask,
            bool enabled,
            string flowId,
            string slotId,
            int slotMaxConcurrency,
            string stepId,
            string moduleTypeId,
            TArgs args,
            CallPolicy policy,
            FlowContext flow,
            ModuleCatalog modules,
            FlowExecution exec)
        {
            var prevOutcome = await prevTask.ConfigureAwait(false);
            if (!prevOutcome.IsOk || !enabled)
            {
                flow.ExecExplainSink?.RecordPipelineStepResult(
                    slotId,
                    stepId,
                    latencyMs: 0,
                    new OutcomeInfo(OutcomeKind.Skipped, enabled ? OutcomeCodes.Skipped : OutcomeCodes.Disabled));
                if (!enabled)
                {
                    EmitDisabledStepTelemetry(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, policy, flow, modules, exec);
                }
                return prevOutcome;
            }

            var execExplain = flow.ExecExplainSink;
            var startTimestamp = execExplain is null ? 0 : flow.TimeProvider.GetTimestamp();

            return await ExecuteStepAsync<TArgs, TCurrent, TCurrent>(
                    flowId,
                    slotId,
                    slotMaxConcurrency,
                    stepId,
                    moduleTypeId,
                    args,
                    policy,
                    prevOutcome.Kind,
                    prevOutcome.Value,
                    flow,
                    modules,
                    exec)
                .RecordPipelineStepResultOnCompletion(execExplain, flow.TimeProvider, startTimestamp, slotId, stepId)
                .ConfigureAwait(false);
        }

        static void EmitDisabledStepTelemetry(
            string flowId,
            string slotId,
            int slotMaxConcurrency,
            string stepId,
            string moduleTypeId,
            CallPolicy policy,
            FlowContext flow,
            ModuleCatalog modules,
            FlowExecution exec)
        {
            var emitTelemetry = RockestraTelemetry.ActivitySource.HasListeners() ||
                RockestraTelemetry.Metrics.CallOutcome.Enabled ||
                RockestraTelemetry.Metrics.CallDurationMs.Enabled;
            if (!emitTelemetry)
            {
                return;
            }

            var ambientActivity = Activity.Current;
            Activity? stepActivity = null;
            if (RockestraTelemetry.ActivitySource.HasListeners())
            {
                stepActivity = RockestraTelemetry.ActivitySource.StartActivity(
                    RockestraTelemetry.ActivityNames.Step,
                    ActivityKind.Internal,
                    exec.TraceParentContext);
                if (stepActivity is not null)
                {
                    stepActivity.SetTag(RockestraTelemetry.AttributeKeys.FlowId, flowId);
                    stepActivity.SetTag(RockestraTelemetry.AttributeKeys.SlotId, slotId);
                    stepActivity.SetTag(RockestraTelemetry.AttributeKeys.StepId, stepId);
                    stepActivity.SetTag(RockestraTelemetry.AttributeKeys.ModuleTypeId, moduleTypeId);
                }

                Activity.Current = ambientActivity;
            }

            var tags = default(RockestraTelemetry.CallStepTelemetryTags);
            if (modules.TryGetMetadata(moduleTypeId, out var moduleMetadata))
            {
                tags.ModuleKind = moduleMetadata.Kind;
                tags.Semantics = RockestraTelemetry.MapSemanticsTagValue(moduleMetadata.Semantics);
            }
            else
            {
                tags.ModuleKind = "unknown";
                tags.Semantics = RockestraTelemetry.MapSemanticsTagValue(ModuleSemantics.Unset);
            }

            tags.Enabled = false;
            tags.GateDecision = RockestraTelemetry.TagValues.Disabled;
            tags.MemoDecision = RockestraTelemetry.TagValues.Disabled;
            tags.BulkheadDecision = slotMaxConcurrency > 0
                ? RockestraTelemetry.TagValues.NotEvaluated
                : RockestraTelemetry.TagValues.Disabled;
            tags.BulkheadAttempted = false;
            tags.EffectiveTimeoutMs = 0;
            tags.RetryMaxAttempts = policy.Retry.MaxAttempts;
            tags.RetryOn = RockestraTelemetry.MapRetryOnTagValue(policy.Retry.On);
            tags.HedgeDelayMs = policy.Hedge.DelayMs;
            tags.HedgeMaxHedges = policy.Hedge.MaxHedges;

            RockestraTelemetry.ApplyCallStepTags(stepActivity, in tags);

            var outcome = Outcome<TCurrent>.Skipped(OutcomeCodes.Disabled);
            RockestraTelemetry.ApplyOutcome(stepActivity, outcome.Kind, outcome.Code);
            RockestraTelemetry.RecordCallMetrics(durationMs: 0, outcome.Kind, in tags);
            stepActivity?.Dispose();
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteStepAsync<TArgs, TIn, TOut>(
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        OutcomeKind inputKind,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec)
        where TArgs : notnull
    {
        var stepStartTimestamp = RockestraTelemetry.Metrics.CallDurationMs.Enabled ? flow.TimeProvider.GetTimestamp() : 0;

        var ambientActivity = Activity.Current;
        Activity? stepActivity = null;
        if (RockestraTelemetry.ActivitySource.HasListeners())
        {
            stepActivity = RockestraTelemetry.ActivitySource.StartActivity(
                RockestraTelemetry.ActivityNames.Step,
                ActivityKind.Internal,
                exec.TraceParentContext);
            if (stepActivity is not null)
            {
                stepActivity.SetTag(RockestraTelemetry.AttributeKeys.FlowId, flowId);
                stepActivity.SetTag(RockestraTelemetry.AttributeKeys.SlotId, slotId);
                stepActivity.SetTag(RockestraTelemetry.AttributeKeys.StepId, stepId);
                stepActivity.SetTag(RockestraTelemetry.AttributeKeys.ModuleTypeId, moduleTypeId);
            }

            Activity.Current = ambientActivity;
        }

        var emitTelemetry = stepActivity is not null || RockestraTelemetry.Metrics.CallOutcome.Enabled || RockestraTelemetry.Metrics.CallDurationMs.Enabled;
        var telemetryTags = default(RockestraTelemetry.CallStepTelemetryTags);
        if (emitTelemetry)
        {
            if (modules.TryGetMetadata(moduleTypeId, out var moduleMetadata))
            {
                telemetryTags.ModuleKind = moduleMetadata.Kind;
                telemetryTags.Semantics = RockestraTelemetry.MapSemanticsTagValue(moduleMetadata.Semantics);
            }
            else
            {
                telemetryTags.ModuleKind = "unknown";
                telemetryTags.Semantics = RockestraTelemetry.MapSemanticsTagValue(ModuleSemantics.Unset);
            }

            telemetryTags.Enabled = true;
            telemetryTags.GateDecision = RockestraTelemetry.TagValues.Disabled;
            telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Disabled;
            telemetryTags.BulkheadDecision = slotMaxConcurrency > 0
                ? RockestraTelemetry.TagValues.NotEvaluated
                : RockestraTelemetry.TagValues.Disabled;
            telemetryTags.BulkheadAttempted = false;
            telemetryTags.EffectiveTimeoutMs = 0;
            telemetryTags.RetryMaxAttempts = policy.Retry.MaxAttempts;
            telemetryTags.RetryOn = RockestraTelemetry.MapRetryOnTagValue(policy.Retry.On);
            telemetryTags.HedgeDelayMs = policy.Hedge.DelayMs;
            telemetryTags.HedgeMaxHedges = policy.Hedge.MaxHedges;
        }

        ValueTask<Outcome<TOut>> ReturnOutcome(Outcome<TOut> outcome)
            => emitTelemetry
                ? new ValueTask<Outcome<TOut>>(FinalizeStepOutcomeValue(outcome, stepActivity, stepStartTimestamp, flow.TimeProvider, in telemetryTags))
                : new ValueTask<Outcome<TOut>>(outcome);

        ValueTask<Outcome<TOut>> ReturnTask(ValueTask<Outcome<TOut>> task)
            => emitTelemetry ? FinalizeStepOutcomeTask(task, stepActivity, stepStartTimestamp, flow.TimeProvider, telemetryTags) : task;

        var execExplain = flow.ExecExplainSink;

        var shadow = policy.Shadow;
        var isShadow = shadow.IsEnabled;

        var needAttrs = policy.Gate.IsEnabled || (isShadow && shadow.IsDeterministic);
        var attrs = needAttrs ? FlowAttributesProvider.Get(flow) : FlowAttributesProvider.Empty;

        if (policy.Gate.IsEnabled)
        {
            var gateEval = GateEvaluator.Evaluate(policy.Gate, attrs);
            execExplain?.RecordGateDecision(slotId, stepId, ExecExplainNodeKind.Step, gateEval.Decision, gateEval.Reason);
            if (gateEval.Reason is ExecExplainGateReason.RolloutSubjectMissing or ExecExplainGateReason.RolloutIn or ExecExplainGateReason.RolloutOut)
            {
                var hashAttr = policy.Gate.Rollout.HashAttr;
                var subject = attrs.TryGet(hashAttr, out var value) && !string.IsNullOrEmpty(value) ? value : null;
                execExplain?.RecordRequestAttr(hashAttr, subject);
            }

            telemetryTags.GateDecision = gateEval.IsInGate ? RockestraTelemetry.TagValues.In : RockestraTelemetry.TagValues.Out;

            if (!gateEval.IsInGate)
            {
                if (typeof(TIn) == typeof(TOut))
                {
                    var value = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);
                    var outcome = inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(value) : Outcome<TOut>.Ok(value);
                    return ReturnOutcome(outcome);
                }

                return ReturnOutcome(Outcome<TOut>.Skipped(OutcomeCodes.GateOut));
            }
        }

        if (isShadow)
        {
            var sampling = ShadowExecution.Evaluate(shadow, attrs);
            execExplain?.RecordShadowDecision(slotId, stepId, ExecExplainNodeKind.Step, sampling.Decision, sampling.Reason);
            if (sampling.Reason is ExecExplainShadowReason.MissingSubject or ExecExplainShadowReason.DeterministicIn or ExecExplainShadowReason.DeterministicOut)
            {
                var hashAttr = shadow.HashAttr;
                var subject = attrs.TryGet(hashAttr, out var value) && !string.IsNullOrEmpty(value) ? value : null;
                execExplain?.RecordRequestAttr(hashAttr, subject);
            }

            if (!sampling.IsSampled)
            {
                if (typeof(TIn) == typeof(TOut))
                {
                    var value = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);
                    var outcome = inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(value) : Outcome<TOut>.Ok(value);
                    return ReturnOutcome(outcome);
                }

                return ReturnOutcome(Outcome<TOut>.Skipped(ShadowExecution.NotSampledCode));
            }
        }

        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
        if (remainingMs <= 0)
        {
            if (isShadow)
            {
                if (typeof(TIn) == typeof(TOut))
                {
                    var value = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);
                    var outcome = inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(value) : Outcome<TOut>.Ok(value);
                    return ReturnOutcome(outcome);
                }

                return ReturnOutcome(Outcome<TOut>.Skipped(ShadowExecution.BudgetExceededCode));
            }

            return ReturnOutcome(Outcome<TOut>.Skipped(OutcomeCodes.DeadlineExceeded));
        }

        var desiredTimeoutMs = (isShadow && shadow.TimeoutMs > 0) ? shadow.TimeoutMs : policy.TimeoutMs;
        telemetryTags.EffectiveTimeoutMs = desiredTimeoutMs > 0 ? desiredTimeoutMs : 0;

        if (execExplain is not null)
        {
            var (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            execExplain.RecordEffectiveTimeout(slotId, stepId, ExecExplainNodeKind.Step, effectiveTimeoutMs, ToExecExplainTimeoutCode(timeoutCode));
        }

        if (isShadow)
        {
            if (typeof(TIn) != typeof(TOut))
            {
                var exception = new InvalidOperationException(
                    $"Shadow pipeline steps must not change types. step_id='{stepId}', module_type_id='{moduleTypeId}', in='{typeof(TIn).Name}', out='{typeof(TOut).Name}'.");

                RockestraTelemetry.RecordException(stepActivity, exception);
                stepActivity?.Dispose();
                throw exception;
            }

            var passThroughValue = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);

            var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);
            var shadowCts = ctsPool.Get(Timeout.InfiniteTimeSpan);
            CancellationTokenRegistration flowCancellationRegistration = default;

            try
            {
                if (flow.CancellationToken.CanBeCanceled)
                {
                    flowCancellationRegistration = flow.CancellationToken.UnsafeRegister(
                        static cts => ((CancellationTokenSource)cts!).Cancel(),
                        shadowCts);
                }

                var shadowFlow = new FlowContext(
                    services: flow.Services,
                    cancellationToken: shadowCts.Token,
                    deadline: flow.Deadline,
                    timeProvider: flow.TimeProvider,
                    slotPlans: flow.SlotPlans)
                {
                    Sink = flow.Sink,
                    PlanMetadata = flow.PlanMetadata,
                };

                ValueTask<Outcome<TOut>> shadowOutcomeTask;
                if (stepActivity is not null)
                {
                    Activity.Current = stepActivity;
                    try
                    {
                        shadowOutcomeTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, shadowFlow, modules, exec, remainingMs);
                    }
                    finally
                    {
                        Activity.Current = ambientActivity;
                    }
                }
                else
                {
                    shadowOutcomeTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, shadowFlow, modules, exec, remainingMs);
                }
                if (shadowOutcomeTask.IsCompletedSuccessfully)
                {
                    flowCancellationRegistration.Dispose();
                    ctsPool.Return(shadowCts);

                    var outcome = inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(passThroughValue) : Outcome<TOut>.Ok(passThroughValue);
                    return ReturnOutcome(outcome);
                }

                var shadowTask = shadowOutcomeTask.AsTask();

                if (shadow.Join == ShadowJoinMode.FlowEnd)
                {
                    exec.Shadows.Register(shadowTask, shadowCts, flowCancellationRegistration, shadow.CapMs);
                    var outcome = inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(passThroughValue) : Outcome<TOut>.Ok(passThroughValue);
                    return ReturnOutcome(outcome);
                }

                return ReturnTask(AwaitJoinAndReturnAsync(exec, shadowTask, shadowCts, flowCancellationRegistration, shadow.CapMs, flow, passThroughValue, inputKind));
            }
            catch
            {
                flowCancellationRegistration.Dispose();
                ctsPool.Return(shadowCts);

                var outcome = inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(passThroughValue) : Outcome<TOut>.Ok(passThroughValue);
                return ReturnOutcome(outcome);
            }

            static async ValueTask<Outcome<TOut>> AwaitJoinAndReturnAsync(
                FlowExecution exec,
                Task shadowTask,
                CancellationTokenSource shadowCts,
                CancellationTokenRegistration flowCancellationRegistration,
                int capMs,
                FlowContext flow,
                TOut passThroughValue,
                OutcomeKind inputKind)
            {
                await exec.Shadows.JoinOneAsync(shadowTask, shadowCts, flowCancellationRegistration, capMs, flow).ConfigureAwait(false);
                return inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(passThroughValue) : Outcome<TOut>.Ok(passThroughValue);
            }
        }

        if (policy.Memo.IsEnabled)
        {
            var memoKey = policy.Memo.Key ?? string.Empty;

            if (policy.Memo.Singleflight)
            {
                if (exec.Memo.TryGetTask<TOut>(memoKey, out var memoTask))
                {
                    execExplain?.RecordMemoDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainMemoDecision.Hit, ExecExplainMemoReason.SingleflightFollower);
                    telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Hit;
                    return ReturnTask(new ValueTask<Outcome<TOut>>(memoTask));
                }

                var memoTcs = exec.Memo.GetOrAddSingleflight<TOut>(memoKey, out memoTask, out var isLeader);
                if (!isLeader)
                {
                    execExplain?.RecordMemoDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainMemoDecision.Hit, ExecExplainMemoReason.SingleflightFollower);
                    telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Hit;
                    return ReturnTask(new ValueTask<Outcome<TOut>>(memoTask));
                }

                execExplain?.RecordMemoDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainMemoDecision.Miss, ExecExplainMemoReason.SingleflightLeader);
                telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Miss;

                ValueTask<Outcome<TOut>> memoLeaderTask;
                telemetryTags.BulkheadAttempted = slotMaxConcurrency > 0;
                if (stepActivity is not null)
                {
                    Activity.Current = stepActivity;
                    try
                    {
                        memoLeaderTask = ExecuteAndSetMemoAsync(memoTcs!, flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
                    }
                    finally
                    {
                        Activity.Current = ambientActivity;
                    }
                }
                else
                {
                    memoLeaderTask = ExecuteAndSetMemoAsync(memoTcs!, flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
                }

                return ReturnTask(memoLeaderTask);
            }

            if (exec.Memo.TryGetCompletedTask<TOut>(memoKey, out var completedTask))
            {
                execExplain?.RecordMemoDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainMemoDecision.Hit, ExecExplainMemoReason.CompletedHit);
                telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Hit;
                return ReturnTask(new ValueTask<Outcome<TOut>>(completedTask));
            }

            execExplain?.RecordMemoDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainMemoDecision.Miss, ExecExplainMemoReason.CompletedStore);
            telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Miss;

            ValueTask<Outcome<TOut>> outcomeTask;
            telemetryTags.BulkheadAttempted = slotMaxConcurrency > 0;
            if (stepActivity is not null)
            {
                Activity.Current = stepActivity;
                try
                {
                    outcomeTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
                }
                finally
                {
                    Activity.Current = ambientActivity;
                }
            }
            else
            {
                outcomeTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
            }
            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                exec.Memo.TryAddCompleted(memoKey, outcome);
                return ReturnOutcome(outcome);
            }

            return ReturnTask(ExecuteAndStoreCompletedMemoAsync(outcomeTask, exec.Memo, memoKey));
        }

        ValueTask<Outcome<TOut>> noMemoTask;
        telemetryTags.BulkheadAttempted = slotMaxConcurrency > 0;
        if (stepActivity is not null)
        {
            Activity.Current = stepActivity;
            try
            {
                noMemoTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
            }
            finally
            {
                Activity.Current = ambientActivity;
            }
        }
        else
        {
            noMemoTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
        }

        return ReturnTask(noMemoTask);

        static ValueTask<Outcome<TOut>> FinalizeStepOutcomeTask(
            ValueTask<Outcome<TOut>> task,
            Activity? stepActivity,
            long stepStartTimestamp,
            TimeProvider timeProvider,
            RockestraTelemetry.CallStepTelemetryTags telemetryTags)
        {
            if (task.IsCompletedSuccessfully)
            {
                return new ValueTask<Outcome<TOut>>(FinalizeStepOutcomeValue(task.Result, stepActivity, stepStartTimestamp, timeProvider, in telemetryTags));
            }

            return AwaitFinalizeAsync(task, stepActivity, stepStartTimestamp, timeProvider, telemetryTags);

            static async ValueTask<Outcome<TOut>> AwaitFinalizeAsync(
                ValueTask<Outcome<TOut>> task,
                Activity? stepActivity,
                long stepStartTimestamp,
                TimeProvider timeProvider,
                RockestraTelemetry.CallStepTelemetryTags telemetryTags)
            {
                Outcome<TOut> outcome;
                try
                {
                    outcome = await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    RockestraTelemetry.RecordException(stepActivity, ex);
                    outcome = Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
                }

                return FinalizeStepOutcomeValue(outcome, stepActivity, stepStartTimestamp, timeProvider, in telemetryTags);
            }
        }

        static Outcome<TOut> FinalizeStepOutcomeValue(
            Outcome<TOut> outcome,
            Activity? stepActivity,
            long stepStartTimestamp,
            TimeProvider timeProvider,
            in RockestraTelemetry.CallStepTelemetryTags telemetryTags)
        {
            var tags = telemetryTags;
            if (!string.Equals(tags.BulkheadDecision, RockestraTelemetry.TagValues.Disabled, StringComparison.Ordinal) &&
                tags.BulkheadAttempted)
            {
                tags.BulkheadDecision =
                    outcome.Kind == OutcomeKind.Rejected && string.Equals(outcome.Code, OutcomeCodes.BulkheadRejected, StringComparison.Ordinal)
                        ? RockestraTelemetry.TagValues.Rejected
                        : RockestraTelemetry.TagValues.Accepted;
            }

            RockestraTelemetry.ApplyCallStepTags(stepActivity, in tags);
            RockestraTelemetry.ApplyOutcome(stepActivity, outcome.Kind, outcome.Code);
            var durationMs = stepStartTimestamp == 0 ? 0 : timeProvider.GetElapsedTime(stepStartTimestamp).TotalMilliseconds;
            RockestraTelemetry.RecordCallMetrics(durationMs, outcome.Kind, in tags);
            stepActivity?.Dispose();
            return outcome;
        }
    }

    private static async ValueTask<Outcome<TOut>> ExecuteAndSetMemoAsync<TArgs, TIn, TOut>(
        TaskCompletionSource<Outcome<TOut>> memoTcs,
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        int desiredTimeoutMs,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec,
        int remainingMs)
        where TArgs : notnull
    {
        var outcome = await ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(flowId, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs)
            .ConfigureAwait(false);
        memoTcs.TrySetResult(outcome);
        return outcome;
    }

    private static async ValueTask<Outcome<TOut>> ExecuteAndStoreCompletedMemoAsync<TOut>(
        ValueTask<Outcome<TOut>> task,
        MemoStore store,
        string memoKey)
    {
        var outcome = await task.ConfigureAwait(false);
        store.TryAddCompleted(memoKey, outcome);
        return outcome;
    }

    private static ValueTask<Outcome<TOut>> ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        int desiredTimeoutMs,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec,
        int remainingMs)
        where TArgs : notnull
    {
        var sink = flow.Sink;

        if (policy.Hedge.IsEnabled)
        {
            if (policy.Retry.IsEnabled)
            {
                return ExecuteCoreWithRetryAndHedgeAsync<TArgs, TIn, TOut>(
                    sink,
                    flowId,
                    slotId,
                    slotMaxConcurrency,
                    stepId,
                    moduleTypeId,
                    args,
                    policy,
                    desiredTimeoutMs,
                    input,
                    flow,
                    modules,
                    exec,
                    remainingMs);
            }

            return ExecuteCoreWithHedgeAsync<TArgs, TIn, TOut>(
                sink,
                flowId,
                slotId,
                slotMaxConcurrency,
                stepId,
                moduleTypeId,
                args,
                policy,
                desiredTimeoutMs,
                input,
                flow,
                modules,
                exec,
                remainingMs);
        }

        var maxAttempts = policy.Retry.MaxAttempts;
        if (maxAttempts <= 1)
        {
            return ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
        }

        var attempt = 1;
        if (sink is not null)
        {
            var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, AttemptKind.Initial);
            sink.Write(in started);
        }

        var task = ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
        if (!task.IsCompletedSuccessfully)
        {
            return AwaitRetryAsync(sink, flowId, task, attempt, maxAttempts, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec);
        }

        var outcome = task.Result;
        if (sink is not null)
        {
            var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, AttemptKind.Initial, outcome.Kind, outcome.Code);
            sink.Write(in completed);
        }

        if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
        {
            if (sink is not null)
            {
                var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attempt);
                sink.Write(in winner);
            }

            return new ValueTask<Outcome<TOut>>(outcome);
        }

        while (true)
        {
            remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
            if (remainingMs <= 0)
            {
                if (sink is not null)
                {
                    var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attempt);
                    sink.Write(in winner);
                }

                return new ValueTask<Outcome<TOut>>(outcome);
            }

            attempt++;
            if (sink is not null)
            {
                var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, AttemptKind.Retry);
                sink.Write(in started);
            }

            task = ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
            if (!task.IsCompletedSuccessfully)
            {
                return AwaitRetryAsync(sink, flowId, task, attempt, maxAttempts, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec);
            }

            outcome = task.Result;
            if (sink is not null)
            {
                var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, AttemptKind.Retry, outcome.Kind, outcome.Code);
                sink.Write(in completed);
            }

            if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
            {
                if (sink is not null)
                {
                    var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attempt);
                    sink.Write(in winner);
                }

                return new ValueTask<Outcome<TOut>>(outcome);
            }
        }

        static async ValueTask<Outcome<TOut>> AwaitRetryAsync(
            IRockestraSink? sink,
            string flowId,
            ValueTask<Outcome<TOut>> task,
            int attempt,
            int maxAttempts,
            string slotId,
            int slotMaxConcurrency,
            string stepId,
            string moduleTypeId,
            TArgs args,
            CallPolicy policy,
            int desiredTimeoutMs,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            FlowExecution exec)
        {
            var outcome = await task.ConfigureAwait(false);
            if (sink is not null)
            {
                var attemptKind = attempt == 1 ? AttemptKind.Initial : AttemptKind.Retry;
                var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, attemptKind, outcome.Kind, outcome.Code);
                sink.Write(in completed);
            }

            while (true)
            {
                if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
                {
                    if (sink is not null)
                    {
                        var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attempt);
                        sink.Write(in winner);
                    }

                    return outcome;
                }

                var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                if (remainingMs <= 0)
                {
                    if (sink is not null)
                    {
                        var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attempt);
                        sink.Write(in winner);
                    }

                    return outcome;
                }

                attempt++;
                if (sink is not null)
                {
                    var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, AttemptKind.Retry);
                    sink.Write(in started);
                }
                outcome = await ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs)
                    .ConfigureAwait(false);
                if (sink is not null)
                {
                    var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attempt, AttemptKind.Retry, outcome.Kind, outcome.Code);
                    sink.Write(in completed);
                }
            }
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteCoreWithRetryAndHedgeAsync<TArgs, TIn, TOut>(
        IRockestraSink? sink,
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        int desiredTimeoutMs,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec,
        int remainingMs)
        where TArgs : notnull
    {
        var maxAttemptsTotal = ComputeMaxAttemptsTotal(policy);
        var maxHedges = policy.Hedge.MaxHedges;
        var delayMs = policy.Hedge.DelayMs;

        if (sink is not null)
        {
            var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, attemptOrdinal: 1, AttemptKind.Initial);
            sink.Write(in started);
        }

        var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
        var (firstTask, firstAttemptCts) = StartAttempt<TArgs, TIn, TOut>(
            slotId,
            slotMaxConcurrency,
            stepId,
            moduleTypeId,
            args,
            policy,
            input,
            flow,
            modules,
            exec,
            timeoutMs,
            timeoutCode);

        return AwaitAttemptsAsync(
            sink,
            flowId,
            firstTask,
            firstAttemptCts,
            slotId,
            slotMaxConcurrency,
            stepId,
            moduleTypeId,
            args,
            policy,
            desiredTimeoutMs,
            input,
            flow,
            modules,
            exec,
            maxAttemptsTotal,
            maxHedges,
            delayMs);

        static async ValueTask<Outcome<TOut>> AwaitAttemptsAsync(
            IRockestraSink? sink,
            string flowId,
            Task<Outcome<TOut>> firstTask,
            CancellationTokenSource? firstAttemptCts,
            string slotId,
            int slotMaxConcurrency,
            string stepId,
            string moduleTypeId,
            TArgs args,
            CallPolicy policy,
            int desiredTimeoutMs,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            FlowExecution exec,
            int maxAttemptsTotal,
            int maxHedges,
            int delayMs)
        {
            var tasks = new List<Task<Outcome<TOut>>>(capacity: maxAttemptsTotal) { firstTask };
            var ctss = new List<CancellationTokenSource?>(capacity: maxAttemptsTotal) { firstAttemptCts };
            List<int>? attemptOrdinals = null;
            List<AttemptKind>? attemptKinds = null;
            if (sink is not null)
            {
                attemptOrdinals = new List<int>(capacity: maxAttemptsTotal) { 1 };
                attemptKinds = new List<AttemptKind>(capacity: maxAttemptsTotal) { AttemptKind.Initial };
            }

            var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);

            var attemptsLaunched = 1;
            var hedgesStarted = 0;
            var lastOutcome = default(Outcome<TOut>);
            var lastCompletedAttemptOrdinal = 0;

            using var delayCts = new CancellationTokenSource();
            var delay = TimeSpan.FromMilliseconds(delayMs);

            while (tasks.Count > 0)
            {
                Task<Outcome<TOut>> completedAttempt;

                if (hedgesStarted < maxHedges &&
                    attemptsLaunched < maxAttemptsTotal &&
                    !flow.CancellationToken.IsCancellationRequested)
                {
                    var anyAttempt = Task.WhenAny(tasks);
                    var waitAnyAttempt = anyAttempt.WaitAsync(delay, flow.TimeProvider, delayCts.Token);
                    await ((Task)waitAnyAttempt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (waitAnyAttempt.IsCompletedSuccessfully || anyAttempt.IsCompleted)
                    {
                        completedAttempt = await anyAttempt.ConfigureAwait(false);
                    }
                    else
                    {
                        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                        if (remainingMs > 0 && attemptsLaunched < maxAttemptsTotal)
                        {
                            var newAttemptOrdinal = attemptsLaunched + 1;
                            if (sink is not null)
                            {
                                var hedgeTriggered = new HedgeTriggered(flowId, slotId, callId: null, stepId, moduleTypeId, newAttemptOrdinal, delayMs);
                                sink.Write(in hedgeTriggered);

                                var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, newAttemptOrdinal, AttemptKind.Hedge);
                                sink.Write(in started);
                            }

                            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                            var (task, attemptCts) = StartAttempt<TArgs, TIn, TOut>(
                                slotId,
                                slotMaxConcurrency,
                                stepId,
                                moduleTypeId,
                                args,
                                policy,
                                input,
                                flow,
                                modules,
                                exec,
                                timeoutMs,
                                timeoutCode);

                            tasks.Add(task);
                            ctss.Add(attemptCts);
                            if (attemptOrdinals is not null)
                            {
                                attemptOrdinals.Add(newAttemptOrdinal);
                                attemptKinds!.Add(AttemptKind.Hedge);
                            }
                            hedgesStarted++;
                            attemptsLaunched++;
                        }
                        else
                        {
                            hedgesStarted = maxHedges;
                        }

                        continue;
                    }
                }
                else
                {
                    completedAttempt = await Task.WhenAny(tasks).ConfigureAwait(false);
                }

                var outcome = await completedAttempt.ConfigureAwait(false);
                var index = tasks.IndexOf(completedAttempt);
                var completedAttemptCts = index >= 0 ? ctss[index] : null;
                var attemptOrdinal = (attemptOrdinals is not null && index >= 0) ? attemptOrdinals[index] : 0;
                var attemptKind = (attemptKinds is not null && index >= 0) ? attemptKinds[index] : AttemptKind.Initial;
                lastOutcome = outcome;
                lastCompletedAttemptOrdinal = attemptOrdinal;

                if (sink is not null)
                {
                    var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attemptOrdinal, attemptKind, outcome.Kind, outcome.Code);
                    sink.Write(in completed);
                }

                if (outcome.IsOk)
                {
                    if (sink is not null)
                    {
                        var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attemptOrdinal);
                        sink.Write(in winner);
                    }

                    await delayCts.CancelAsync();

                    for (var i = 0; i < tasks.Count; i++)
                    {
                        if (ReferenceEquals(tasks[i], completedAttempt))
                        {
                            continue;
                        }

                        var cts = ctss[i];
                        if (cts is null)
                        {
                            continue;
                        }

                        if (!tasks[i].IsCompleted)
                        {
                            TryCancelNoThrow(cts);
                        }
                    }

                    if (index >= 0)
                    {
                        if (completedAttemptCts is not null)
                        {
                            ctsPool.Return(completedAttemptCts);
                        }

                        tasks.RemoveAt(index);
                        ctss.RemoveAt(index);
                        if (attemptOrdinals is not null)
                        {
                            attemptOrdinals.RemoveAt(index);
                            attemptKinds!.RemoveAt(index);
                        }
                    }
                    else if (completedAttemptCts is not null)
                    {
                        ctsPool.Return(completedAttemptCts);
                    }

                    while (tasks.Count > 0)
                    {
                        var remaining = await Task.WhenAny(tasks).ConfigureAwait(false);
                        var remainingOutcome = await remaining.ConfigureAwait(false);

                        var remainingIndex = tasks.IndexOf(remaining);
                        if (remainingIndex < 0)
                        {
                            continue;
                        }

                        var remainingOrdinal = attemptOrdinals is not null ? attemptOrdinals[remainingIndex] : 0;
                        var remainingKind = attemptKinds is not null ? attemptKinds[remainingIndex] : AttemptKind.Initial;

                        if (sink is not null)
                        {
                            var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, remainingOrdinal, remainingKind, remainingOutcome.Kind, remainingOutcome.Code);
                            sink.Write(in completed);
                        }

                        var remainingAttemptCts = ctss[remainingIndex];
                        if (remainingAttemptCts is not null)
                        {
                            ctsPool.Return(remainingAttemptCts);
                        }

                        tasks.RemoveAt(remainingIndex);
                        ctss.RemoveAt(remainingIndex);
                        if (attemptOrdinals is not null)
                        {
                            attemptOrdinals.RemoveAt(remainingIndex);
                            attemptKinds!.RemoveAt(remainingIndex);
                        }
                    }

                    return outcome;
                }

                if (index >= 0)
                {
                    if (completedAttemptCts is not null)
                    {
                        ctsPool.Return(completedAttemptCts);
                    }
                    tasks.RemoveAt(index);
                    ctss.RemoveAt(index);
                    if (attemptOrdinals is not null)
                    {
                        attemptOrdinals.RemoveAt(index);
                        attemptKinds!.RemoveAt(index);
                    }
                }

                if (attemptsLaunched < maxAttemptsTotal &&
                    policy.Retry.IsEnabled &&
                    policy.Retry.ShouldRetry(outcome.Kind) &&
                    !flow.CancellationToken.IsCancellationRequested)
                {
                    var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                    if (remainingMs > 0)
                    {
                        var newAttemptOrdinal = attemptsLaunched + 1;
                        if (sink is not null)
                        {
                            var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, newAttemptOrdinal, AttemptKind.Retry);
                            sink.Write(in started);
                        }

                        var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                        var (task, attemptCts) = StartAttempt<TArgs, TIn, TOut>(
                            slotId,
                            slotMaxConcurrency,
                            stepId,
                            moduleTypeId,
                            args,
                            policy,
                            input,
                            flow,
                            modules,
                            exec,
                            timeoutMs,
                            timeoutCode);

                        tasks.Add(task);
                        ctss.Add(attemptCts);
                        if (attemptOrdinals is not null)
                        {
                            attemptOrdinals.Add(newAttemptOrdinal);
                            attemptKinds!.Add(AttemptKind.Retry);
                        }
                        attemptsLaunched++;
                    }
                }
            }

            await delayCts.CancelAsync();

            if (sink is not null && lastCompletedAttemptOrdinal != 0)
            {
                var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: lastCompletedAttemptOrdinal);
                sink.Write(in winner);
            }

            return lastOutcome;
        }

        static void TryCancelNoThrow(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteCoreWithHedgeAsync<TArgs, TIn, TOut>(
        IRockestraSink? sink,
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        int desiredTimeoutMs,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec,
        int remainingMs)
        where TArgs : notnull
    {
        var maxHedges = policy.Hedge.MaxHedges;
        var delayMs = policy.Hedge.DelayMs;

        if (sink is not null)
        {
            var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, attemptOrdinal: 1, AttemptKind.Initial);
            sink.Write(in started);
        }

        var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
        var (firstTask, firstAttemptCts) = StartAttempt<TArgs, TIn, TOut>(
            slotId,
            slotMaxConcurrency,
            stepId,
            moduleTypeId,
            args,
            policy,
            input,
            flow,
            modules,
            exec,
            timeoutMs,
            timeoutCode);

        if (firstTask.IsCompletedSuccessfully)
        {
            var outcome = firstTask.Result;
            if (firstAttemptCts is not null)
            {
                CancellationTokenSourcePool.Create(flow.TimeProvider).Return(firstAttemptCts);
            }
            if (sink is not null)
            {
                var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attemptOrdinal: 1, AttemptKind.Initial, outcome.Kind, outcome.Code);
                sink.Write(in completed);

                var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: 1);
                sink.Write(in winner);
            }

            return new ValueTask<Outcome<TOut>>(outcome);
        }

        return AwaitHedgesAsync(firstTask, firstAttemptCts);

        async ValueTask<Outcome<TOut>> AwaitHedgesAsync(Task<Outcome<TOut>> firstTask, CancellationTokenSource? firstAttemptCts)
        {
            var tasks = new List<Task<Outcome<TOut>>>(capacity: maxHedges + 1) { firstTask };
            var ctss = new List<CancellationTokenSource?>(capacity: maxHedges + 1) { firstAttemptCts };
            List<int>? attemptOrdinals = null;
            if (sink is not null)
            {
                attemptOrdinals = new List<int>(capacity: maxHedges + 1) { 1 };
            }

            var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);

            using var delayCts = new CancellationTokenSource();
            var delay = TimeSpan.FromMilliseconds(delayMs);

            var hedgesStarted = 0;
            var lastOutcome = default(Outcome<TOut>);
            var lastCompletedAttemptOrdinal = 0;

            while (tasks.Count > 0)
            {
                Task<Outcome<TOut>> completedAttempt;

                if (hedgesStarted < maxHedges && !flow.CancellationToken.IsCancellationRequested)
                {
                    var anyAttempt = Task.WhenAny(tasks);
                    var waitAnyAttempt = anyAttempt.WaitAsync(delay, flow.TimeProvider, delayCts.Token);
                    await ((Task)waitAnyAttempt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (!waitAnyAttempt.IsCompletedSuccessfully)
                    {
                        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                        if (remainingMs > 0)
                        {
                            var newAttemptOrdinal = hedgesStarted + 2;
                            if (sink is not null)
                            {
                                var hedgeTriggered = new HedgeTriggered(flowId, slotId, callId: null, stepId, moduleTypeId, newAttemptOrdinal, delayMs);
                                sink.Write(in hedgeTriggered);

                                var started = new AttemptStarted(flowId, slotId, callId: null, stepId, moduleTypeId, newAttemptOrdinal, AttemptKind.Hedge);
                                sink.Write(in started);
                            }

                            (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                            var (task, attemptCts) = StartAttempt<TArgs, TIn, TOut>(
                                slotId,
                                slotMaxConcurrency,
                                stepId,
                                moduleTypeId,
                                args,
                                policy,
                                input,
                                flow,
                                modules,
                                exec,
                                timeoutMs,
                                timeoutCode);

                            tasks.Add(task);
                            ctss.Add(attemptCts);
                            attemptOrdinals?.Add(newAttemptOrdinal);
                            hedgesStarted++;
                        }
                        else
                        {
                            hedgesStarted = maxHedges;
                        }

                        continue;
                    }

                    completedAttempt = await anyAttempt.ConfigureAwait(false);
                }
                else
                {
                    completedAttempt = await Task.WhenAny(tasks).ConfigureAwait(false);
                }

                var outcome = await completedAttempt.ConfigureAwait(false);
                var index = tasks.IndexOf(completedAttempt);
                var completedAttemptCts = index >= 0 ? ctss[index] : null;
                var attemptOrdinal = (attemptOrdinals is not null && index >= 0) ? attemptOrdinals[index] : 0;
                var attemptKind = attemptOrdinal == 1 ? AttemptKind.Initial : AttemptKind.Hedge;
                lastOutcome = outcome;
                lastCompletedAttemptOrdinal = attemptOrdinal;

                if (sink is not null)
                {
                    var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, attemptOrdinal, attemptKind, outcome.Kind, outcome.Code);
                    sink.Write(in completed);
                }

                if (outcome.IsOk)
                {
                    if (sink is not null)
                    {
                        var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: attemptOrdinal);
                        sink.Write(in winner);
                    }

                    await delayCts.CancelAsync();

                    for (var i = 0; i < tasks.Count; i++)
                    {
                        if (ReferenceEquals(tasks[i], completedAttempt))
                        {
                            continue;
                        }

                        var cts = ctss[i];
                        if (cts is null)
                        {
                            continue;
                        }

                        if (!tasks[i].IsCompleted)
                        {
                            TryCancelNoThrow(cts);
                        }
                    }

                    if (index >= 0)
                    {
                        if (completedAttemptCts is not null)
                        {
                            ctsPool.Return(completedAttemptCts);
                        }

                        tasks.RemoveAt(index);
                        ctss.RemoveAt(index);
                        attemptOrdinals?.RemoveAt(index);
                    }
                    else if (completedAttemptCts is not null)
                    {
                        ctsPool.Return(completedAttemptCts);
                    }

                    while (tasks.Count > 0)
                    {
                        var remaining = await Task.WhenAny(tasks).ConfigureAwait(false);
                        var remainingOutcome = await remaining.ConfigureAwait(false);

                        var remainingIndex = tasks.IndexOf(remaining);
                        if (remainingIndex < 0)
                        {
                            continue;
                        }

                        var remainingOrdinal = attemptOrdinals is not null ? attemptOrdinals[remainingIndex] : 0;
                        var remainingKind = remainingOrdinal == 1 ? AttemptKind.Initial : AttemptKind.Hedge;

                        if (sink is not null)
                        {
                            var completed = new AttemptCompleted(flowId, slotId, callId: null, stepId, moduleTypeId, remainingOrdinal, remainingKind, remainingOutcome.Kind, remainingOutcome.Code);
                            sink.Write(in completed);
                        }

                        var remainingAttemptCts = ctss[remainingIndex];
                        if (remainingAttemptCts is not null)
                        {
                            ctsPool.Return(remainingAttemptCts);
                        }

                        tasks.RemoveAt(remainingIndex);
                        ctss.RemoveAt(remainingIndex);
                        attemptOrdinals?.RemoveAt(remainingIndex);
                    }

                    return outcome;
                }

                if (index >= 0)
                {
                    if (completedAttemptCts is not null)
                    {
                        ctsPool.Return(completedAttemptCts);
                    }
                    tasks.RemoveAt(index);
                    ctss.RemoveAt(index);
                    attemptOrdinals?.RemoveAt(index);
                }
            }

            await delayCts.CancelAsync();
            if (sink is not null && lastCompletedAttemptOrdinal != 0)
            {
                var winner = new WinnerChosen(flowId, slotId, callId: null, stepId, moduleTypeId, winnerAttemptOrdinal: lastCompletedAttemptOrdinal);
                sink.Write(in winner);
            }

            return lastOutcome;
        }

        static void TryCancelNoThrow(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static (Task<Outcome<TOut>> Task, CancellationTokenSource? AttemptCts) StartAttempt<TArgs, TIn, TOut>(
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec,
        int timeoutMs,
        string timeoutCode)
        where TArgs : notnull
    {
        var execExplain = flow.ExecExplainSink;

        BulkheadLimiter? slotBulkhead = null;
        BulkheadLimiter? limitBulkhead = null;

        if (slotMaxConcurrency > 0)
        {
            slotBulkhead = exec.Bulkheads.GetOrAdd($"slot:{slotId}", slotMaxConcurrency);
            if (!slotBulkhead.TryAcquire())
            {
                execExplain?.RecordBulkheadDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.SlotRejected);
                return (Task.FromResult(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected)), AttemptCts: null);
            }

            var limitKey = policy.Bulkhead.LimitKey;
            if (limitKey is not null)
            {
                limitBulkhead = exec.Bulkheads.GetOrAdd($"limit:{limitKey}", slotMaxConcurrency);
                if (!limitBulkhead.TryAcquire())
                {
                    slotBulkhead.Release();
                    execExplain?.RecordBulkheadDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.LimitRejected);
                    return (Task.FromResult(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected)), AttemptCts: null);
                }
            }

            execExplain?.RecordBulkheadDecision(
                slotId,
                stepId,
                ExecExplainNodeKind.Step,
                ExecExplainBulkheadDecision.Accepted,
                limitKey is not null ? ExecExplainBulkheadReason.LimitAcquired : ExecExplainBulkheadReason.SlotAcquired);
        }

        var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);
        var timeout = timeoutMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(timeoutMs);
        var attemptCts = ctsPool.Get(timeout);
        CancellationTokenRegistration flowCancellationRegistration = default;

        try
        {
            if (flow.CancellationToken.CanBeCanceled)
            {
                flowCancellationRegistration = flow.CancellationToken.UnsafeRegister(
                    static cts => ((CancellationTokenSource)cts!).Cancel(),
                    attemptCts);
            }

            var entry = modules.Get<TArgs, TIn, TOut>(moduleTypeId);

            var ctx = new ModuleContext<TArgs, TIn>(
                slotId,
                ExecExplainNodeKind.Step,
                callId: stepId,
                moduleTypeId,
                args,
                input,
                flow,
                attemptCts.Token);

            var task = entry.ExecuteAsync(ctx);
            if (task.IsCompletedSuccessfully)
            {
                flowCancellationRegistration.Dispose();
                ctsPool.Return(attemptCts);
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                return (Task.FromResult(task.Result), AttemptCts: null);
            }

            return (AwaitWithCancellationAsync(task, flow, attemptCts, timeoutCode, flowCancellationRegistration, slotBulkhead, limitBulkhead).AsTask(), attemptCts);
        }
        catch (OperationCanceledException)
        {
            var isTimeout = attemptCts.IsCancellationRequested && !flow.CancellationToken.IsCancellationRequested;
            flowCancellationRegistration.Dispose();
            ctsPool.Return(attemptCts);
            limitBulkhead?.Release();
            slotBulkhead?.Release();

            return (Task.FromResult(
                flow.CancellationToken.IsCancellationRequested
                    ? Outcome<TOut>.Canceled()
                    : isTimeout
                    ? Outcome<TOut>.Timeout(timeoutCode)
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation)), AttemptCts: null);
        }
        catch (Exception)
        {
            flowCancellationRegistration.Dispose();
            ctsPool.Return(attemptCts);
            limitBulkhead?.Release();
            slotBulkhead?.Release();
            return (Task.FromResult(Outcome<TOut>.Fail(ErrorCodes.UnhandledException)), AttemptCts: null);
        }

        static async ValueTask<Outcome<TOut>> AwaitWithCancellationAsync(
            ValueTask<Outcome<TOut>> task,
            FlowContext flow,
            CancellationTokenSource attemptCts,
            string timeoutCode,
            CancellationTokenRegistration flowCancellationRegistration,
            BulkheadLimiter? slotBulkhead,
            BulkheadLimiter? limitBulkhead)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flow.CancellationToken.IsCancellationRequested)
            {
                return Outcome<TOut>.Canceled();
            }
            catch (OperationCanceledException) when (attemptCts.IsCancellationRequested)
            {
                return Outcome<TOut>.Timeout(timeoutCode);
            }
            catch (OperationCanceledException)
            {
                return Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation);
            }
            catch (Exception)
            {
                return Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            }
            finally
            {
                flowCancellationRegistration.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();
            }
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteCoreAsync<TArgs, TIn, TOut>(
        string slotId,
        int slotMaxConcurrency,
        string stepId,
        string moduleTypeId,
        TArgs args,
        CallPolicy policy,
        int desiredTimeoutMs,
        TIn input,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec,
        int remainingMs)
        where TArgs : notnull
    {
        var execExplain = flow.ExecExplainSink;

        BulkheadLimiter? slotBulkhead = null;
        BulkheadLimiter? limitBulkhead = null;

        if (slotMaxConcurrency > 0)
        {
            slotBulkhead = exec.Bulkheads.GetOrAdd($"slot:{slotId}", slotMaxConcurrency);
            if (!slotBulkhead.TryAcquire())
            {
                execExplain?.RecordBulkheadDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.SlotRejected);
                return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected));
            }

            var limitKey = policy.Bulkhead.LimitKey;
            if (limitKey is not null)
            {
                limitBulkhead = exec.Bulkheads.GetOrAdd($"limit:{limitKey}", slotMaxConcurrency);
                if (!limitBulkhead.TryAcquire())
                {
                    slotBulkhead.Release();
                    execExplain?.RecordBulkheadDecision(slotId, stepId, ExecExplainNodeKind.Step, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.LimitRejected);
                    return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected));
                }
            }

            execExplain?.RecordBulkheadDecision(
                slotId,
                stepId,
                ExecExplainNodeKind.Step,
                ExecExplainBulkheadDecision.Accepted,
                limitKey is not null ? ExecExplainBulkheadReason.LimitAcquired : ExecExplainBulkheadReason.SlotAcquired);
        }

        var (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
        var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);
        var timeout = effectiveTimeoutMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(effectiveTimeoutMs);
        var attemptCts = ctsPool.Get(timeout);
        CancellationTokenRegistration flowCancellationRegistration = default;

        try
        {
            if (flow.CancellationToken.CanBeCanceled)
            {
                flowCancellationRegistration = flow.CancellationToken.UnsafeRegister(
                    static cts => ((CancellationTokenSource)cts!).Cancel(),
                    attemptCts);
            }

            var entry = modules.Get<TArgs, TIn, TOut>(moduleTypeId);

            var ctx = new ModuleContext<TArgs, TIn>(
                slotId,
                ExecExplainNodeKind.Step,
                callId: stepId,
                moduleTypeId,
                args,
                input,
                flow,
                attemptCts.Token);

            var task = entry.ExecuteAsync(ctx);
            if (task.IsCompletedSuccessfully)
            {
                flowCancellationRegistration.Dispose();
                ctsPool.Return(attemptCts);
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                return new ValueTask<Outcome<TOut>>(task.Result);
            }

            return AwaitWithCancellationAsync(task, flow, attemptCts, timeoutCode, flowCancellationRegistration, ctsPool, slotBulkhead, limitBulkhead);
        }
        catch (OperationCanceledException)
        {
            var isTimeout = attemptCts.IsCancellationRequested && !flow.CancellationToken.IsCancellationRequested;
            flowCancellationRegistration.Dispose();
            ctsPool.Return(attemptCts);
            limitBulkhead?.Release();
            slotBulkhead?.Release();

            return new ValueTask<Outcome<TOut>>(
                flow.CancellationToken.IsCancellationRequested
                    ? Outcome<TOut>.Canceled()
                    : isTimeout
                    ? Outcome<TOut>.Timeout(timeoutCode)
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation));
        }
        catch (Exception)
        {
            flowCancellationRegistration.Dispose();
            ctsPool.Return(attemptCts);
            limitBulkhead?.Release();
            slotBulkhead?.Release();
            return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Fail(ErrorCodes.UnhandledException));
        }

        static async ValueTask<Outcome<TOut>> AwaitWithCancellationAsync(
            ValueTask<Outcome<TOut>> task,
            FlowContext flow,
            CancellationTokenSource attemptCts,
            string timeoutCode,
            CancellationTokenRegistration flowCancellationRegistration,
            CancellationTokenSourcePool ctsPool,
            BulkheadLimiter? slotBulkhead,
            BulkheadLimiter? limitBulkhead)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flow.CancellationToken.IsCancellationRequested)
            {
                return Outcome<TOut>.Canceled();
            }
            catch (OperationCanceledException) when (attemptCts.IsCancellationRequested)
            {
                return Outcome<TOut>.Timeout(timeoutCode);
            }
            catch (OperationCanceledException)
            {
                return Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation);
            }
            catch (Exception)
            {
                return Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            }
            finally
            {
                flowCancellationRegistration.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();

                ctsPool.Return(attemptCts);
            }
        }
    }

    private static int GetRemainingBudgetMs(TimeProvider time, DateTimeOffset deadline)
    {
        var remaining = deadline - time.GetUtcNow();
        var ms = (long)remaining.TotalMilliseconds;
        if (ms >= int.MaxValue)
        {
            return int.MaxValue;
        }

        return (int)ms;
    }

    private static (int TimeoutMs, string TimeoutCode) ComputeEffectiveTimeoutMs(int desiredTimeoutMs, int remainingMs)
    {
        if (desiredTimeoutMs <= 0 || desiredTimeoutMs > remainingMs)
        {
            return (remainingMs, OutcomeCodes.DeadlineTimeout);
        }

        return (desiredTimeoutMs, OutcomeCodes.Timeout);
    }

    private static ExecExplainTimeoutCode ToExecExplainTimeoutCode(string timeoutCode)
        => string.Equals(timeoutCode, OutcomeCodes.Timeout, StringComparison.Ordinal)
            ? ExecExplainTimeoutCode.Timeout
            : string.Equals(timeoutCode, OutcomeCodes.DeadlineTimeout, StringComparison.Ordinal)
                ? ExecExplainTimeoutCode.DeadlineTimeout
                : ExecExplainTimeoutCode.Unset;

    private static int ComputeMaxAttemptsTotal(CallPolicy policy)
    {
        var maxAttemptsTotal = 1;

        var retryAttempts = policy.Retry.MaxAttempts;
        if (retryAttempts > maxAttemptsTotal)
        {
            maxAttemptsTotal = retryAttempts;
        }

        if (policy.Hedge.IsEnabled)
        {
            var hedgeAttempts = 1 + policy.Hedge.MaxHedges;
            if (hedgeAttempts > maxAttemptsTotal)
            {
                maxAttemptsTotal = hedgeAttempts;
            }
        }

        return maxAttemptsTotal;
    }
}

public readonly struct PipelineStepInfo
{
    private readonly string _stepId;
    private readonly string _moduleTypeId;
    private readonly CallPolicy _policy;
    private readonly bool _isOptional;
    private readonly bool _defaultEnabled;

    internal PipelineStepInfo(string stepId, string moduleTypeId, CallPolicy policy, bool isOptional, bool defaultEnabled)
    {
        ArgumentException.ThrowIfNullOrEmpty(stepId);
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);

        _stepId = stepId;
        _moduleTypeId = moduleTypeId;
        _policy = policy;
        _isOptional = isOptional;
        _defaultEnabled = defaultEnabled;
    }

    public string StepId => _stepId;

    public string ModuleTypeId => _moduleTypeId;

    public CallPolicy Policy => _policy;

    public bool IsOptional => _isOptional;

    public bool DefaultEnabled => _defaultEnabled;
}

public sealed class PipelineSlotPlan<TStart, TEnd> : ISlotPlan
{
    private readonly PipelineExecutor<TStart, TEnd> _executor;
    private readonly int _maxConcurrency;
    private readonly PipelineStepInfo[] _steps;

    internal PipelineSlotPlan(string slotId, PipelineExecutor<TStart, TEnd> executor, int maxConcurrency, PipelineStepInfo[] steps)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);

        ArgumentNullException.ThrowIfNull(executor);

        if (maxConcurrency < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "MaxConcurrency must be >= 0 (0 means unset).");
        }

        ArgumentNullException.ThrowIfNull(steps);

        SlotId = slotId;
        _executor = executor;
        _maxConcurrency = maxConcurrency;
        _steps = steps;
    }

    public string SlotId { get; }

    public SlotKind Kind => SlotKind.Pipeline;

    public int StepCount => _steps.Length;

    public int MaxConcurrency => _maxConcurrency;

    public ReadOnlySpan<PipelineStepInfo> Steps => _steps;

    internal ValueTask<Outcome<TEnd>> ExecuteAsync(string flowId, TStart input, FlowContext flow, ModuleCatalog modules, FlowExecution exec)
        => _executor(flowId, input, flow, modules, exec);
}

internal delegate ValueTask<Outcome<TOut>> PipelineExecutor<in TIn, TOut>(string flowId, TIn input, FlowContext flow, ModuleCatalog modules, FlowExecution exec);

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
