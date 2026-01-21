namespace Rockestra.Core;

using System.Diagnostics;

public readonly struct SlotBuilder
{
    private readonly string _flowId;
    private readonly string _slotId;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;
    private readonly FlowExecution _exec;

    internal SlotBuilder(string flowId, string slotId, FlowContext flow, ModuleCatalog modules, FlowExecution exec)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(exec);

        _flowId = flowId;
        _slotId = slotId;
        _flow = flow;
        _modules = modules;
        _exec = exec;
    }

    public ParallelSlotInvoker<TIn, TOut> Parallel<TIn, TOut>(SlotGuardrails? guardrails = null)
        => new(_flowId, _slotId, guardrails, _flow, _modules, _exec);

    public PipelineSlotInvoker<TStart, TEnd> Pipeline<TStart, TEnd>(SlotGuardrails? guardrails = null)
        => new(_flowId, _slotId, guardrails, _flow, _modules, _exec);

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
    private readonly FlowExecution _exec;

    internal ParallelSlotInvoker(
        string flowId,
        string slotId,
        SlotGuardrails? guardrails,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec)
    {
        _flowId = flowId;
        _slotId = slotId;
        _guardrails = guardrails;
        _flow = flow;
        _modules = modules;
        _exec = exec;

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
        var execExplain = _flow.ExecExplainSink;
        execExplain?.SnapshotParallelSlot(_flowId, plan);

        if (calls.Length == 0)
        {
            execExplain?.RecordParallelSlotResults(_slotId, results);
            return new ValueTask<CallOutcome<TOut>[]>(results);
        }

        ValueTask[]? pending = null;
        var pendingCount = 0;
        var time = _flow.TimeProvider;
        var attrs = FlowAttributesProvider.Get(_flow);
        var sink = _flow.Sink;
        BulkheadStore? bulkheads = null;
        BulkheadLimiter? slotBulkheadLimiter = null;
        string? slotBulkheadKey = null;

        string? firstLimitKey = null;
        BulkheadLimiter? firstLimitBulkheadLimiter = null;
        Dictionary<string, BulkheadLimiter>? limitKeyToLimiter = null;

        var traceParentContext = _exec.TraceParentContext;
        var ambientActivity = Activity.Current;
        var emitCallTracing = RockestraTelemetry.ActivitySource.HasListeners();

        for (var i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            var callId = call.CallId;
            var moduleTypeId = call.ModuleTypeId;
            var policy = call.Policy;

            Activity? callActivity = null;
            if (emitCallTracing)
            {
                callActivity = RockestraTelemetry.ActivitySource.StartActivity(
                    RockestraTelemetry.ActivityNames.Call,
                    ActivityKind.Internal,
                    traceParentContext);
                if (callActivity is not null)
                {
                    callActivity.SetTag(RockestraTelemetry.AttributeKeys.FlowId, _flowId);
                    callActivity.SetTag(RockestraTelemetry.AttributeKeys.SlotId, _slotId);
                    callActivity.SetTag(RockestraTelemetry.AttributeKeys.CallId, callId);
                    callActivity.SetTag(RockestraTelemetry.AttributeKeys.ModuleTypeId, moduleTypeId);
                }

                Activity.Current = ambientActivity;
            }

            var emitTelemetry = callActivity is not null || RockestraTelemetry.Metrics.CallOutcome.Enabled || RockestraTelemetry.Metrics.CallDurationMs.Enabled;
            var telemetryTags = default(RockestraTelemetry.CallStepTelemetryTags);
            if (emitTelemetry)
            {
                if (_modules.TryGetMetadata(moduleTypeId, out var moduleMetadata))
                {
                    telemetryTags.ModuleKind = moduleMetadata.Kind;
                    telemetryTags.Semantics = RockestraTelemetry.MapSemanticsTagValue(moduleMetadata.Semantics);
                }
                else
                {
                    telemetryTags.ModuleKind = "unknown";
                    telemetryTags.Semantics = RockestraTelemetry.MapSemanticsTagValue(ModuleSemantics.Unset);
                }

                telemetryTags.Enabled = call.Enabled;
                telemetryTags.GateDecision = RockestraTelemetry.TagValues.Disabled;
                telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Disabled;
                telemetryTags.BulkheadDecision = plan.MaxConcurrency > 0
                    ? RockestraTelemetry.TagValues.NotEvaluated
                    : RockestraTelemetry.TagValues.Disabled;
                telemetryTags.BulkheadAttempted = false;
                telemetryTags.EffectiveTimeoutMs = 0;
                telemetryTags.RetryMaxAttempts = policy.Retry.MaxAttempts;
                telemetryTags.RetryOn = RockestraTelemetry.MapRetryOnTagValue(policy.Retry.On);
                telemetryTags.HedgeDelayMs = policy.Hedge.DelayMs;
                telemetryTags.HedgeMaxHedges = policy.Hedge.MaxHedges;
            }

            if (!call.Enabled)
            {
                var outcome = Outcome<TOut>.Skipped(OutcomeCodes.Disabled);
                results[i] = new CallOutcome<TOut>(
                    callId,
                    moduleTypeId,
                    latencyMs: 0,
                    outcome);
                FinalizeCallTelemetry(callActivity, durationMs: 0, in outcome, in telemetryTags);
                continue;
            }

            if (policy.Gate.IsEnabled)
            {
                var gateEval = GateEvaluator.Evaluate(policy.Gate, attrs);
                execExplain?.RecordGateDecision(_slotId, callId, ExecExplainNodeKind.Call, gateEval.Decision, gateEval.Reason);
                if (gateEval.Reason is ExecExplainGateReason.RolloutSubjectMissing or ExecExplainGateReason.RolloutIn or ExecExplainGateReason.RolloutOut)
                {
                    var hashAttr = policy.Gate.Rollout.HashAttr;
                    var subject = attrs.TryGet(hashAttr, out var value) && !string.IsNullOrEmpty(value) ? value : null;
                    execExplain?.RecordRequestAttr(hashAttr, subject);
                }

                telemetryTags.GateDecision = gateEval.IsInGate ? RockestraTelemetry.TagValues.In : RockestraTelemetry.TagValues.Out;
                if (!gateEval.IsInGate)
                {
                    var outcome = Outcome<TOut>.Skipped(OutcomeCodes.GateOut);
                    results[i] = new CallOutcome<TOut>(
                        callId,
                        moduleTypeId,
                        latencyMs: 0,
                        outcome);
                    FinalizeCallTelemetry(callActivity, durationMs: 0, in outcome, in telemetryTags);
                    continue;
                }
            }

            var shadow = policy.Shadow;
            var isShadow = shadow.IsEnabled;
            if (isShadow)
            {
                var sampling = ShadowExecution.Evaluate(shadow, attrs);
                execExplain?.RecordShadowDecision(_slotId, callId, ExecExplainNodeKind.Call, sampling.Decision, sampling.Reason);
                if (sampling.Reason is ExecExplainShadowReason.MissingSubject or ExecExplainShadowReason.DeterministicIn or ExecExplainShadowReason.DeterministicOut)
                {
                    var hashAttr = shadow.HashAttr;
                    var subject = attrs.TryGet(hashAttr, out var value) && !string.IsNullOrEmpty(value) ? value : null;
                    execExplain?.RecordRequestAttr(hashAttr, subject);
                }

                if (!sampling.IsSampled)
                {
                    var outcome = Outcome<TOut>.Skipped(ShadowExecution.NotSampledCode);
                    results[i] = new CallOutcome<TOut>(
                        callId,
                        moduleTypeId,
                        latencyMs: 0,
                        outcome);
                    FinalizeCallTelemetry(callActivity, durationMs: 0, in outcome, in telemetryTags);
                    continue;
                }
            }

            var remainingMs = GetRemainingBudgetMs(time, _flow.Deadline);
            if (remainingMs <= 0)
            {
                var outcome = Outcome<TOut>.Skipped(isShadow ? ShadowExecution.BudgetExceededCode : OutcomeCodes.DeadlineExceeded);
                results[i] = new CallOutcome<TOut>(
                    callId,
                    moduleTypeId,
                    latencyMs: 0,
                    outcome);
                FinalizeCallTelemetry(callActivity, durationMs: 0, in outcome, in telemetryTags);
                continue;
            }

            var desiredTimeoutMs = (isShadow && shadow.TimeoutMs > 0) ? shadow.TimeoutMs : policy.TimeoutMs;
            telemetryTags.EffectiveTimeoutMs = desiredTimeoutMs > 0 ? desiredTimeoutMs : 0;

            if (execExplain is not null)
            {
                var (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                execExplain.RecordEffectiveTimeout(_slotId, callId, ExecExplainNodeKind.Call, effectiveTimeoutMs, ToExecExplainTimeoutCode(timeoutCode));
            }

            if (isShadow)
            {
                BulkheadLimiter? shadowSlotBulkheadLimiter = null;
                BulkheadLimiter? shadowLimitBulkheadLimiter = null;

                if (plan.MaxConcurrency > 0)
                {
                    bulkheads ??= _exec.Bulkheads;

                    slotBulkheadLimiter ??= bulkheads.GetOrAdd(
                        slotBulkheadKey ??= string.Concat("slot:", _slotId),
                        plan.MaxConcurrency);

                    shadowSlotBulkheadLimiter = slotBulkheadLimiter;

                    var limitKey = policy.Bulkhead.LimitKey;
                    if (limitKey is not null)
                    {
                        BulkheadLimiter limitBulkheadLimiter;

                        if (firstLimitKey is not null && string.Equals(limitKey, firstLimitKey, StringComparison.Ordinal))
                        {
                            limitBulkheadLimiter = firstLimitBulkheadLimiter!;
                        }
                        else if (limitKeyToLimiter is not null && limitKeyToLimiter.TryGetValue(limitKey, out var limiter))
                        {
                            limitBulkheadLimiter = limiter;
                        }
                        else
                        {
                            limitBulkheadLimiter = bulkheads.GetOrAdd(string.Concat("limit:", limitKey), plan.MaxConcurrency);
                            if (firstLimitKey is null)
                            {
                                firstLimitKey = limitKey;
                                firstLimitBulkheadLimiter = limitBulkheadLimiter;
                            }
                            else
                            {
                                limitKeyToLimiter ??= new Dictionary<string, BulkheadLimiter>(StringComparer.Ordinal)
                                {
                                    { firstLimitKey, firstLimitBulkheadLimiter! },
                                };
                                limitKeyToLimiter.Add(limitKey, limitBulkheadLimiter);
                            }
                        }

                        shadowLimitBulkheadLimiter = limitBulkheadLimiter;
                    }
                }

                var shadowStartTimestamp = time.GetTimestamp();

                var ctsPool = CancellationTokenSourcePool.Create(_flow.TimeProvider);
                var shadowCts = ctsPool.Get(Timeout.InfiniteTimeSpan);
                CancellationTokenRegistration shadowFlowCancellationRegistration = default;

                try
                {
                    if (_flow.CancellationToken.CanBeCanceled)
                    {
                        shadowFlowCancellationRegistration = _flow.CancellationToken.UnsafeRegister(
                            static cts => ((CancellationTokenSource)cts!).Cancel(),
                            shadowCts);
                    }

                    var shadowFlow = new FlowContext(
                        services: _flow.Services,
                        cancellationToken: shadowCts.Token,
                        deadline: _flow.Deadline,
                        timeProvider: _flow.TimeProvider,
                        slotPlans: _flow.SlotPlans)
                    {
                        Sink = _flow.Sink,
                        PlanMetadata = _flow.PlanMetadata,
                    };

                    ValueTask<Outcome<TOut>> shadowOutcomeTask;
                    telemetryTags.BulkheadAttempted = plan.MaxConcurrency > 0;
                    if (callActivity is not null)
                    {
                        Activity.Current = callActivity;
                        try
                        {
                            shadowOutcomeTask = ExecuteWithRetryAsync(
                                sink,
                                _flowId,
                                _slotId,
                                callId,
                                moduleTypeId,
                                call,
                                input,
                                shadowFlow,
                                _modules,
                                policy,
                                desiredTimeoutMs,
                                remainingMs,
                                shadowSlotBulkheadLimiter,
                                shadowLimitBulkheadLimiter,
                                time);
                        }
                        finally
                        {
                            Activity.Current = ambientActivity;
                        }
                    }
                    else
                    {
                        shadowOutcomeTask = ExecuteWithRetryAsync(
                            sink,
                            _flowId,
                            _slotId,
                            callId,
                            moduleTypeId,
                            call,
                            input,
                            shadowFlow,
                            _modules,
                            policy,
                            desiredTimeoutMs,
                            remainingMs,
                            shadowSlotBulkheadLimiter,
                            shadowLimitBulkheadLimiter,
                            time);
                    }

                    if (shadowOutcomeTask.IsCompletedSuccessfully)
                    {
                        shadowFlowCancellationRegistration.Dispose();
                        ctsPool.Return(shadowCts);

                        var shadowOutcome = shadowOutcomeTask.Result;
                        var durationMs = time.GetElapsedTime(shadowStartTimestamp).TotalMilliseconds;
                        results[i] = new CallOutcome<TOut>(
                            callId,
                            moduleTypeId,
                            latencyMs: (int)durationMs,
                            shadowOutcome);
                        FinalizeCallTelemetry(callActivity, durationMs: durationMs, in shadowOutcome, in telemetryTags);
                        continue;
                    }

                    var shadowTask = shadowOutcomeTask.AsTask();

                    if (shadow.Join == ShadowJoinMode.FlowEnd)
                    {
                        _exec.Shadows.Register(shadowTask, shadowCts, shadowFlowCancellationRegistration, shadow.CapMs);

                        var outcome = Outcome<TOut>.Skipped(ShadowExecution.DeferredCode);
                        results[i] = new CallOutcome<TOut>(
                            callId,
                            moduleTypeId,
                            latencyMs: 0,
                            outcome);
                        FinalizeCallTelemetry(callActivity, durationMs: 0, in outcome, in telemetryTags);
                        continue;
                    }

                    pending ??= new ValueTask[calls.Length];
                    pending[pendingCount++] = AwaitJoinAndSetShadowAsync(
                        results,
                        index: i,
                        callId,
                        moduleTypeId,
                        shadowStartTimestamp,
                        shadowTask,
                        shadowCts,
                        shadowFlowCancellationRegistration,
                        shadow.CapMs,
                        _exec,
                        _flow,
                        time,
                        callActivity,
                        telemetryTags);
                    continue;
                }
                catch
                {
                    shadowFlowCancellationRegistration.Dispose();
                    ctsPool.Return(shadowCts);

                    var outcome = Outcome<TOut>.Skipped(ErrorCodes.UnhandledException);
                    results[i] = new CallOutcome<TOut>(
                        callId,
                        moduleTypeId,
                        latencyMs: 0,
                        outcome);
                    FinalizeCallTelemetry(callActivity, durationMs: 0, in outcome, in telemetryTags);
                    continue;
                }
            }

            var memoKey = (string?)null;
            var storeCompletedMemo = false;

            TaskCompletionSource<Outcome<TOut>>? memoTcs = null;
            if (policy.Memo.IsEnabled)
            {
                memoKey = policy.Memo.Key ?? string.Empty;

                if (policy.Memo.Singleflight)
                {
                    if (_exec.Memo.TryGetTask<TOut>(memoKey, out var memoTask))
                    {
                        execExplain?.RecordMemoDecision(_slotId, callId, ExecExplainNodeKind.Call, ExecExplainMemoDecision.Hit, ExecExplainMemoReason.SingleflightFollower);
                        telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Hit;

                        var memoStartTimestamp = time.GetTimestamp();
                        var memoOutcomeTask = new ValueTask<Outcome<TOut>>(memoTask);

                        if (memoOutcomeTask.IsCompletedSuccessfully)
                        {
                            var memoOutcome = memoOutcomeTask.Result;
                            results[i] = new CallOutcome<TOut>(
                                callId,
                                moduleTypeId,
                                latencyMs: (int)time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds,
                                memoOutcome);
                            FinalizeCallTelemetry(callActivity, durationMs: time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds, in memoOutcome, in telemetryTags);
                            continue;
                        }

                        pending ??= new ValueTask[calls.Length];
                        pending[pendingCount++] = AwaitAndSetAsync(
                            results,
                            index: i,
                            callId,
                            moduleTypeId,
                            memoStartTimestamp,
                            memoOutcomeTask,
                            time,
                            callActivity,
                            telemetryTags);
                        continue;
                    }

                    memoTcs = _exec.Memo.GetOrAddSingleflight<TOut>(memoKey, out memoTask, out var isLeader);
                    if (!isLeader)
                    {
                        execExplain?.RecordMemoDecision(_slotId, callId, ExecExplainNodeKind.Call, ExecExplainMemoDecision.Hit, ExecExplainMemoReason.SingleflightFollower);
                        telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Hit;

                        var memoStartTimestamp = time.GetTimestamp();
                        var memoOutcomeTask = new ValueTask<Outcome<TOut>>(memoTask);

                        if (memoOutcomeTask.IsCompletedSuccessfully)
                        {
                            var memoOutcome = memoOutcomeTask.Result;
                            results[i] = new CallOutcome<TOut>(
                                callId,
                                moduleTypeId,
                                latencyMs: (int)time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds,
                                memoOutcome);
                            FinalizeCallTelemetry(callActivity, durationMs: time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds, in memoOutcome, in telemetryTags);
                            continue;
                        }

                        pending ??= new ValueTask[calls.Length];
                        pending[pendingCount++] = AwaitAndSetAsync(
                            results,
                            index: i,
                            callId,
                            moduleTypeId,
                            memoStartTimestamp,
                            memoOutcomeTask,
                            time,
                            callActivity,
                            telemetryTags);
                        continue;
                    }

                    execExplain?.RecordMemoDecision(_slotId, callId, ExecExplainNodeKind.Call, ExecExplainMemoDecision.Miss, ExecExplainMemoReason.SingleflightLeader);
                    telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Miss;
                }
                else if (_exec.Memo.TryGetCompletedTask<TOut>(memoKey, out var memoTask))
                {
                    execExplain?.RecordMemoDecision(_slotId, callId, ExecExplainNodeKind.Call, ExecExplainMemoDecision.Hit, ExecExplainMemoReason.CompletedHit);
                    telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Hit;

                    var memoStartTimestamp = time.GetTimestamp();
                    var memoOutcome = memoTask.Result;
                    results[i] = new CallOutcome<TOut>(
                        callId,
                        moduleTypeId,
                        latencyMs: (int)time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds,
                        memoOutcome);
                    FinalizeCallTelemetry(callActivity, durationMs: time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds, in memoOutcome, in telemetryTags);
                    continue;
                }
                else
                {
                    execExplain?.RecordMemoDecision(_slotId, callId, ExecExplainNodeKind.Call, ExecExplainMemoDecision.Miss, ExecExplainMemoReason.CompletedStore);
                    telemetryTags.MemoDecision = RockestraTelemetry.TagValues.Miss;
                    storeCompletedMemo = true;
                }
            }

            BulkheadLimiter? attemptSlotBulkheadLimiter = null;
            BulkheadLimiter? attemptLimitBulkheadLimiter = null;
            if (plan.MaxConcurrency > 0)
            {
                bulkheads ??= _exec.Bulkheads;

                slotBulkheadLimiter ??= bulkheads.GetOrAdd(
                    slotBulkheadKey ??= string.Concat("slot:", _slotId),
                    plan.MaxConcurrency);

                attemptSlotBulkheadLimiter = slotBulkheadLimiter;

                var limitKey = policy.Bulkhead.LimitKey;
                if (limitKey is not null)
                {
                    BulkheadLimiter limitBulkheadLimiter;
                    if (firstLimitKey is not null &&
                        string.Equals(firstLimitKey, limitKey, StringComparison.Ordinal))
                    {
                        limitBulkheadLimiter = firstLimitBulkheadLimiter!;
                    }
                    else if (limitKeyToLimiter is not null &&
                             limitKeyToLimiter.TryGetValue(limitKey, out var limiter))
                    {
                        limitBulkheadLimiter = limiter;
                    }
                    else
                    {
                        limitBulkheadLimiter = bulkheads.GetOrAdd(string.Concat("limit:", limitKey), plan.MaxConcurrency);
                        if (firstLimitKey is null)
                        {
                            firstLimitKey = limitKey;
                            firstLimitBulkheadLimiter = limitBulkheadLimiter;
                        }
                        else
                        {
                            limitKeyToLimiter ??= new Dictionary<string, BulkheadLimiter>(StringComparer.Ordinal)
                            {
                                { firstLimitKey, firstLimitBulkheadLimiter! },
                            };
                            limitKeyToLimiter.Add(limitKey, limitBulkheadLimiter);
                        }
                    }

                    attemptLimitBulkheadLimiter = limitBulkheadLimiter;
                }
            }

            var startTimestamp = time.GetTimestamp();

            ValueTask<Outcome<TOut>> outcomeTask;
            telemetryTags.BulkheadAttempted = plan.MaxConcurrency > 0;
            if (callActivity is not null)
            {
                Activity.Current = callActivity;
                try
                {
                    outcomeTask = ExecuteWithRetryAsync(
                        sink,
                        _flowId,
                        _slotId,
                        callId,
                        moduleTypeId,
                        call,
                        input,
                        _flow,
                        _modules,
                        policy,
                        desiredTimeoutMs,
                        remainingMs,
                        attemptSlotBulkheadLimiter,
                        attemptLimitBulkheadLimiter,
                        time);
                }
                finally
                {
                    Activity.Current = ambientActivity;
                }
            }
            else
            {
                outcomeTask = ExecuteWithRetryAsync(
                    sink,
                    _flowId,
                    _slotId,
                    callId,
                    moduleTypeId,
                    call,
                    input,
                    _flow,
                    _modules,
                    policy,
                    desiredTimeoutMs,
                    remainingMs,
                    attemptSlotBulkheadLimiter,
                    attemptLimitBulkheadLimiter,
                    time);
            }
            if (memoTcs is not null)
            {
                outcomeTask = SetMemoAsync(outcomeTask, memoTcs);
            }
            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                if (storeCompletedMemo)
                {
                    _exec.Memo.TryAddCompleted(memoKey!, outcome);
                }

                var durationMs = time.GetElapsedTime(startTimestamp).TotalMilliseconds;
                results[i] = new CallOutcome<TOut>(
                    callId,
                    moduleTypeId,
                    latencyMs: (int)durationMs,
                    outcome);
                FinalizeCallTelemetry(callActivity, durationMs: durationMs, in outcome, in telemetryTags);
                continue;
            }

            if (storeCompletedMemo)
            {
                outcomeTask = StoreCompletedMemoAsync(outcomeTask, _exec.Memo, memoKey!);
            }

            pending ??= new ValueTask[calls.Length];
            pending[pendingCount++] = AwaitAndSetAsync(
                results,
                index: i,
                callId,
                moduleTypeId,
                startTimestamp,
                outcomeTask,
                time,
                callActivity,
                telemetryTags);
        }

        if (pendingCount == 0)
        {
            execExplain?.RecordParallelSlotResults(_slotId, results);
            return new ValueTask<CallOutcome<TOut>[]>(results);
        }

        return AwaitPendingAndRecordAsync(results, pending!, pendingCount, execExplain, _slotId);

        static async ValueTask AwaitAndSetAsync(
            CallOutcome<TOut>[] results,
            int index,
            string callId,
            string moduleTypeId,
            long startTimestamp,
            ValueTask<Outcome<TOut>> outcomeTask,
            TimeProvider time,
            Activity? callActivity,
            RockestraTelemetry.CallStepTelemetryTags telemetryTags)
        {
            var outcome = await outcomeTask.ConfigureAwait(false);

            var durationMs = time.GetElapsedTime(startTimestamp).TotalMilliseconds;
            results[index] = new CallOutcome<TOut>(callId, moduleTypeId, latencyMs: (int)durationMs, outcome);
            FinalizeCallTelemetry(callActivity, durationMs: durationMs, in outcome, in telemetryTags);
        }

        static async ValueTask AwaitJoinAndSetShadowAsync(
            CallOutcome<TOut>[] results,
            int index,
            string callId,
            string moduleTypeId,
            long startTimestamp,
            Task<Outcome<TOut>> shadowTask,
            CancellationTokenSource shadowCts,
            CancellationTokenRegistration shadowFlowCancellationRegistration,
            int capMs,
            FlowExecution exec,
            FlowContext flow,
            TimeProvider time,
            Activity? callActivity,
            RockestraTelemetry.CallStepTelemetryTags telemetryTags)
        {
            await exec.Shadows.JoinOneAsync(shadowTask, shadowCts, shadowFlowCancellationRegistration, capMs, flow).ConfigureAwait(false);

            Outcome<TOut> outcome;
            try
            {
                outcome = await shadowTask.ConfigureAwait(false);
            }
            catch
            {
                outcome = Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            }

            var durationMs = time.GetElapsedTime(startTimestamp).TotalMilliseconds;
            results[index] = new CallOutcome<TOut>(
                callId,
                moduleTypeId,
                latencyMs: (int)durationMs,
                outcome);
            FinalizeCallTelemetry(callActivity, durationMs: durationMs, in outcome, in telemetryTags);
        }

        static async ValueTask<CallOutcome<TOut>[]> AwaitPendingAndRecordAsync(
            CallOutcome<TOut>[] results,
            ValueTask[] pending,
            int pendingCount,
            ExecExplainSink? execExplain,
            string slotId)
        {
            for (var i = 0; i < pendingCount; i++)
            {
                await pending[i].ConfigureAwait(false);
            }

            execExplain?.RecordParallelSlotResults(slotId, results);
            return results;
        }

        static int GetRemainingBudgetMs(TimeProvider time, DateTimeOffset deadline)
        {
            var remaining = deadline - time.GetUtcNow();
            var ms = (long)remaining.TotalMilliseconds;
            if (ms >= int.MaxValue)
            {
                return int.MaxValue;
            }

            return (int)ms;
        }

        static (int TimeoutMs, string TimeoutCode) ComputeEffectiveTimeoutMs(int desiredTimeoutMs, int remainingMs)
        {
            if (desiredTimeoutMs <= 0 || desiredTimeoutMs > remainingMs)
            {
                return (remainingMs, OutcomeCodes.DeadlineTimeout);
            }

            return (desiredTimeoutMs, OutcomeCodes.Timeout);
        }

        static ExecExplainTimeoutCode ToExecExplainTimeoutCode(string timeoutCode)
            => string.Equals(timeoutCode, OutcomeCodes.Timeout, StringComparison.Ordinal)
                ? ExecExplainTimeoutCode.Timeout
                : string.Equals(timeoutCode, OutcomeCodes.DeadlineTimeout, StringComparison.Ordinal)
                    ? ExecExplainTimeoutCode.DeadlineTimeout
                    : ExecExplainTimeoutCode.Unset;

        static int ComputeMaxAttemptsTotal(CallPolicy policy)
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

        static (Task<Outcome<TOut>> Task, CancellationTokenSource? AttemptCts) StartAttempt(
            ExecExplainSink? execExplain,
            string slotId,
            string callId,
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            int timeoutMs,
            string timeoutCode,
            BulkheadLimiter? slotBulkheadLimiter,
            BulkheadLimiter? limitBulkheadLimiter)
        {
            BulkheadLimiter? acquiredSlotBulkhead = null;
            BulkheadLimiter? acquiredLimitBulkhead = null;

            if (slotBulkheadLimiter is not null)
            {
                if (!slotBulkheadLimiter.TryAcquire())
                {
                    execExplain?.RecordBulkheadDecision(slotId, callId, ExecExplainNodeKind.Call, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.SlotRejected);
                    return (Task.FromResult(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected)), AttemptCts: null);
                }

                acquiredSlotBulkhead = slotBulkheadLimiter;
            }

            if (limitBulkheadLimiter is not null)
            {
                if (!limitBulkheadLimiter.TryAcquire())
                {
                    acquiredSlotBulkhead?.Release();
                    execExplain?.RecordBulkheadDecision(slotId, callId, ExecExplainNodeKind.Call, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.LimitRejected);
                    return (Task.FromResult(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected)), AttemptCts: null);
                }

                acquiredLimitBulkhead = limitBulkheadLimiter;
            }

            if (execExplain is not null && (slotBulkheadLimiter is not null || limitBulkheadLimiter is not null))
            {
                execExplain.RecordBulkheadDecision(
                    slotId,
                    callId,
                    ExecExplainNodeKind.Call,
                    ExecExplainBulkheadDecision.Accepted,
                    limitBulkheadLimiter is not null ? ExecExplainBulkheadReason.LimitAcquired : ExecExplainBulkheadReason.SlotAcquired);
            }

            var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);
            var timeout = timeoutMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(timeoutMs);
            var attemptCts = ctsPool.Get(timeout);

            var task = ExecuteWithTimeoutAsync(
                slotId,
                call,
                input,
                flow,
                modules,
                attemptCts,
                timeoutCode,
                ctsPool,
                acquiredSlotBulkhead,
                acquiredLimitBulkhead,
                returnAttemptCtsToPool: false);

            if (task.IsCompletedSuccessfully)
            {
                ctsPool.Return(attemptCts);
                return (Task.FromResult(task.Result), AttemptCts: null);
            }

            return (task.AsTask(), attemptCts);
        }

        static ValueTask<Outcome<TOut>> ExecuteWithHedgeAsync(
            IRockestraSink? sink,
            string flowId,
            string slotId,
            string callId,
            string moduleTypeId,
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            CallPolicy policy,
            int desiredTimeoutMs,
            int remainingMs,
            BulkheadLimiter? slotBulkheadLimiter,
            BulkheadLimiter? limitBulkheadLimiter,
            TimeProvider time)
        {
            var maxHedges = policy.Hedge.MaxHedges;
            var delayMs = policy.Hedge.DelayMs;
            var execExplain = ExecExplainSink.TryGetFrom(sink);

            if (sink is not null)
            {
                var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, attemptOrdinal: 1, AttemptKind.Initial);
                sink.Write(in started);
            }

            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            var (firstTask, firstAttemptCts) = StartAttempt(execExplain, slotId, callId, call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

            if (firstTask.IsCompletedSuccessfully)
            {
                var outcome = firstTask.Result;
                if (firstAttemptCts is not null)
                {
                    CancellationTokenSourcePool.Create(flow.TimeProvider).Return(firstAttemptCts);
                }

                if (sink is not null)
                {
                    var completed = new AttemptCompleted(
                        flowId,
                        slotId,
                        callId,
                        stepId: null,
                        moduleTypeId,
                        attemptOrdinal: 1,
                        AttemptKind.Initial,
                        outcome.Kind,
                        outcome.Code);
                    sink.Write(in completed);

                    var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: 1);
                    sink.Write(in winner);
                }

                return new ValueTask<Outcome<TOut>>(outcome);
            }

             return AwaitHedgesAsync(
                 sink,
                 execExplain,
                 flowId,
                 slotId,
                 callId,
                 moduleTypeId,
                 firstTask,
                 firstAttemptCts,
                 call,
                 input,
                 flow,
                 modules,
                 policy,
                  desiredTimeoutMs,
                  maxHedges,
                  delayMs,
                  slotBulkheadLimiter,
                  limitBulkheadLimiter,
                  time);

              static async ValueTask<Outcome<TOut>> AwaitHedgesAsync(
                  IRockestraSink? sink,
                  ExecExplainSink? execExplain,
                  string flowId,
                 string slotId,
                 string callId,
                 string moduleTypeId,
                 Task<Outcome<TOut>> firstTask,
                 CancellationTokenSource? firstAttemptCts,
                IParallelSlotCall<TIn, TOut> call,
                TIn input,
                FlowContext flow,
                ModuleCatalog modules,
                CallPolicy policy,
                int desiredTimeoutMs,
                int maxHedges,
                int delayMs,
                BulkheadLimiter? slotBulkheadLimiter,
                BulkheadLimiter? limitBulkheadLimiter,
                TimeProvider time)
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
                        var waitAnyAttempt = anyAttempt.WaitAsync(delay, time, delayCts.Token);
                        await ((Task)waitAnyAttempt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        if (!waitAnyAttempt.IsCompletedSuccessfully)
                        {
                            var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                            if (remainingMs > 0)
                            {
                                var newAttemptOrdinal = hedgesStarted + 2;
                                if (sink is not null)
                                {
                                    var hedgeTriggered = new HedgeTriggered(flowId, slotId, callId, stepId: null, moduleTypeId, newAttemptOrdinal, delayMs);
                                    sink.Write(in hedgeTriggered);

                                    var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, newAttemptOrdinal, AttemptKind.Hedge);
                                    sink.Write(in started);
                                }

                                var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                                var (task, attemptCts) = StartAttempt(execExplain, slotId, callId, call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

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
                        var completed = new AttemptCompleted(
                            flowId,
                            slotId,
                            callId,
                            stepId: null,
                            moduleTypeId,
                            attemptOrdinal,
                            attemptKind,
                            outcome.Kind,
                            outcome.Code);
                        sink.Write(in completed);
                    }

                    if (outcome.IsOk)
                    {
                        if (sink is not null)
                        {
                            var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attemptOrdinal);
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
                                var completed = new AttemptCompleted(
                                    flowId,
                                    slotId,
                                    callId,
                                    stepId: null,
                                    moduleTypeId,
                                    remainingOrdinal,
                                    remainingKind,
                                    remainingOutcome.Kind,
                                    remainingOutcome.Code);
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
                    var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: lastCompletedAttemptOrdinal);
                    sink.Write(in winner);
                }

                return lastOutcome;
            }
        }

        static ValueTask<Outcome<TOut>> ExecuteWithRetryAndHedgeAsync(
            IRockestraSink? sink,
            string flowId,
            string slotId,
            string callId,
            string moduleTypeId,
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            CallPolicy policy,
            int desiredTimeoutMs,
            int remainingMs,
            BulkheadLimiter? slotBulkheadLimiter,
            BulkheadLimiter? limitBulkheadLimiter,
            TimeProvider time)
        {
            var maxAttemptsTotal = ComputeMaxAttemptsTotal(policy);
            var maxHedges = policy.Hedge.MaxHedges;
            var delayMs = policy.Hedge.DelayMs;
            var execExplain = ExecExplainSink.TryGetFrom(sink);

            if (sink is not null)
            {
                var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, attemptOrdinal: 1, AttemptKind.Initial);
                sink.Write(in started);
            }

            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            var (firstTask, firstAttemptCts) = StartAttempt(execExplain, slotId, callId, call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

            return AwaitAttemptsAsync(
                sink,
                execExplain,
                flowId,
                slotId,
                callId,
                moduleTypeId,
                firstTask,
                firstAttemptCts,
                call,
                input,
                flow,
                modules,
                policy,
                desiredTimeoutMs,
                maxAttemptsTotal,
                maxHedges,
                delayMs,
                slotBulkheadLimiter,
                limitBulkheadLimiter,
                time);

            static async ValueTask<Outcome<TOut>> AwaitAttemptsAsync(
                IRockestraSink? sink,
                ExecExplainSink? execExplain,
                string flowId,
                string slotId,
                string callId,
                string moduleTypeId,
                Task<Outcome<TOut>> firstTask,
                CancellationTokenSource? firstAttemptCts,
                IParallelSlotCall<TIn, TOut> call,
                TIn input,
                FlowContext flow,
                ModuleCatalog modules,
                CallPolicy policy,
                int desiredTimeoutMs,
                int maxAttemptsTotal,
                int maxHedges,
                int delayMs,
                BulkheadLimiter? slotBulkheadLimiter,
                BulkheadLimiter? limitBulkheadLimiter,
                TimeProvider time)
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
                        var waitAnyAttempt = anyAttempt.WaitAsync(delay, time, delayCts.Token);
                        await ((Task)waitAnyAttempt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        if (waitAnyAttempt.IsCompletedSuccessfully || anyAttempt.IsCompleted)
                        {
                            completedAttempt = await anyAttempt.ConfigureAwait(false);
                        }
                        else
                        {
                            var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                            if (remainingMs > 0 && attemptsLaunched < maxAttemptsTotal)
                            {
                                var newAttemptOrdinal = attemptsLaunched + 1;
                                if (sink is not null)
                                {
                                    var hedgeTriggered = new HedgeTriggered(flowId, slotId, callId, stepId: null, moduleTypeId, newAttemptOrdinal, delayMs);
                                    sink.Write(in hedgeTriggered);

                                    var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, newAttemptOrdinal, AttemptKind.Hedge);
                                    sink.Write(in started);
                                }

                                var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                                var (task, attemptCts) = StartAttempt(execExplain, slotId, callId, call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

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
                        var completed = new AttemptCompleted(
                            flowId,
                            slotId,
                            callId,
                            stepId: null,
                            moduleTypeId,
                            attemptOrdinal,
                            attemptKind,
                            outcome.Kind,
                            outcome.Code);
                        sink.Write(in completed);
                    }

                    if (outcome.IsOk)
                    {
                        if (sink is not null)
                        {
                            var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attemptOrdinal);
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
                                var completed = new AttemptCompleted(
                                    flowId,
                                    slotId,
                                    callId,
                                    stepId: null,
                                    moduleTypeId,
                                    remainingOrdinal,
                                    remainingKind,
                                    remainingOutcome.Kind,
                                    remainingOutcome.Code);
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
                        var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                        if (remainingMs > 0)
                        {
                            var newAttemptOrdinal = attemptsLaunched + 1;
                            if (sink is not null)
                            {
                                var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, newAttemptOrdinal, AttemptKind.Retry);
                                sink.Write(in started);
                            }

                            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                            var (task, attemptCts) = StartAttempt(execExplain, slotId, callId, call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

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
                    var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: lastCompletedAttemptOrdinal);
                    sink.Write(in winner);
                }

                return lastOutcome;
            }
        }

        static ValueTask<Outcome<TOut>> ExecuteWithRetryAsync(
            IRockestraSink? sink,
            string flowId,
            string slotId,
            string callId,
            string moduleTypeId,
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            CallPolicy policy,
            int desiredTimeoutMs,
            int remainingMs,
            BulkheadLimiter? slotBulkheadLimiter,
            BulkheadLimiter? limitBulkheadLimiter,
            TimeProvider time)
        {
            var execExplain = ExecExplainSink.TryGetFrom(sink);

            if (policy.Hedge.IsEnabled)
            {
                if (policy.Retry.IsEnabled)
                {
                    return ExecuteWithRetryAndHedgeAsync(sink, flowId, slotId, callId, moduleTypeId, call, input, flow, modules, policy, desiredTimeoutMs, remainingMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
                }

                return ExecuteWithHedgeAsync(sink, flowId, slotId, callId, moduleTypeId, call, input, flow, modules, policy, desiredTimeoutMs, remainingMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
            }

            var maxAttempts = policy.Retry.MaxAttempts;

            if (maxAttempts <= 1)
            {
                var (singleAttemptTimeoutMs, singleAttemptTimeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                return ExecuteAttemptWithBulkheadsAsync(execExplain, slotId, callId, call, input, flow, modules, singleAttemptTimeoutMs, singleAttemptTimeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);
            }

            var attempt = 1;
            if (sink is not null)
            {
                var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, AttemptKind.Initial);
                sink.Write(in started);
            }

            var (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            var task = ExecuteAttemptWithBulkheadsAsync(execExplain, slotId, callId, call, input, flow, modules, effectiveTimeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

            if (!task.IsCompletedSuccessfully)
            {
                return AwaitRetryAsync(sink, execExplain, flowId, slotId, callId, moduleTypeId, task, attempt, maxAttempts, call, input, flow, modules, policy, desiredTimeoutMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
            }

            var outcome = task.Result;
            if (sink is not null)
            {
                var completed = new AttemptCompleted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, AttemptKind.Initial, outcome.Kind, outcome.Code);
                sink.Write(in completed);
            }

            if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
            {
                if (sink is not null)
                {
                    var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attempt);
                    sink.Write(in winner);
                }

                return new ValueTask<Outcome<TOut>>(outcome);
            }

            while (true)
            {
                remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                if (remainingMs <= 0)
                {
                    if (sink is not null)
                    {
                        var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attempt);
                        sink.Write(in winner);
                    }

                    return new ValueTask<Outcome<TOut>>(outcome);
                }

                attempt++;
                (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);

                if (sink is not null)
                {
                    var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, AttemptKind.Retry);
                    sink.Write(in started);
                }

                task = ExecuteAttemptWithBulkheadsAsync(execExplain, slotId, callId, call, input, flow, modules, effectiveTimeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);
                if (!task.IsCompletedSuccessfully)
                {
                    return AwaitRetryAsync(sink, execExplain, flowId, slotId, callId, moduleTypeId, task, attempt, maxAttempts, call, input, flow, modules, policy, desiredTimeoutMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
                }

                outcome = task.Result;
                if (sink is not null)
                {
                    var completed = new AttemptCompleted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, AttemptKind.Retry, outcome.Kind, outcome.Code);
                    sink.Write(in completed);
                }

                if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
                {
                    if (sink is not null)
                    {
                        var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attempt);
                        sink.Write(in winner);
                    }

                    return new ValueTask<Outcome<TOut>>(outcome);
                }
            }

            static async ValueTask<Outcome<TOut>> AwaitRetryAsync(
                IRockestraSink? sink,
                ExecExplainSink? execExplain,
                string flowId,
                string slotId,
                string callId,
                string moduleTypeId,
                ValueTask<Outcome<TOut>> task,
                int attempt,
                int maxAttempts,
                IParallelSlotCall<TIn, TOut> call,
                TIn input,
                FlowContext flow,
                ModuleCatalog modules,
                CallPolicy policy,
                int desiredTimeoutMs,
                BulkheadLimiter? slotBulkheadLimiter,
                BulkheadLimiter? limitBulkheadLimiter,
                TimeProvider time)
            {
                var outcome = await task.ConfigureAwait(false);
                if (sink is not null)
                {
                    var attemptKind = attempt == 1 ? AttemptKind.Initial : AttemptKind.Retry;
                    var completed = new AttemptCompleted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, attemptKind, outcome.Kind, outcome.Code);
                    sink.Write(in completed);
                }

                while (true)
                {
                    if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
                    {
                        if (sink is not null)
                        {
                            var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attempt);
                            sink.Write(in winner);
                        }

                        return outcome;
                    }

                    var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                    if (remainingMs <= 0)
                    {
                        if (sink is not null)
                        {
                            var winner = new WinnerChosen(flowId, slotId, callId, stepId: null, moduleTypeId, winnerAttemptOrdinal: attempt);
                            sink.Write(in winner);
                        }

                        return outcome;
                    }

                    attempt++;

                    var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                    if (sink is not null)
                    {
                        var started = new AttemptStarted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, AttemptKind.Retry);
                        sink.Write(in started);
                    }

                    outcome = await ExecuteAttemptWithBulkheadsAsync(execExplain, slotId, callId, call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter)
                        .ConfigureAwait(false);
                    if (sink is not null)
                    {
                        var completed = new AttemptCompleted(flowId, slotId, callId, stepId: null, moduleTypeId, attempt, AttemptKind.Retry, outcome.Kind, outcome.Code);
                        sink.Write(in completed);
                    }
                }
            }
        }

        static ValueTask<Outcome<TOut>> ExecuteAttemptWithBulkheadsAsync(
            ExecExplainSink? execExplain,
            string slotId,
            string callId,
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            int timeoutMs,
            string timeoutCode,
            BulkheadLimiter? slotBulkheadLimiter,
            BulkheadLimiter? limitBulkheadLimiter)
        {
            BulkheadLimiter? acquiredSlotBulkhead = null;
            BulkheadLimiter? acquiredLimitBulkhead = null;

            if (slotBulkheadLimiter is not null)
            {
                if (!slotBulkheadLimiter.TryAcquire())
                {
                    execExplain?.RecordBulkheadDecision(slotId, callId, ExecExplainNodeKind.Call, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.SlotRejected);
                    return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected));
                }

                acquiredSlotBulkhead = slotBulkheadLimiter;
            }

            if (limitBulkheadLimiter is not null)
            {
                if (!limitBulkheadLimiter.TryAcquire())
                {
                    acquiredSlotBulkhead?.Release();
                    execExplain?.RecordBulkheadDecision(slotId, callId, ExecExplainNodeKind.Call, ExecExplainBulkheadDecision.Rejected, ExecExplainBulkheadReason.LimitRejected);
                    return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected(OutcomeCodes.BulkheadRejected));
                }

                acquiredLimitBulkhead = limitBulkheadLimiter;
            }

            if (execExplain is not null && (slotBulkheadLimiter is not null || limitBulkheadLimiter is not null))
            {
                execExplain.RecordBulkheadDecision(
                    slotId,
                    callId,
                    ExecExplainNodeKind.Call,
                    ExecExplainBulkheadDecision.Accepted,
                    limitBulkheadLimiter is not null ? ExecExplainBulkheadReason.LimitAcquired : ExecExplainBulkheadReason.SlotAcquired);
            }

            var ctsPool = CancellationTokenSourcePool.Create(flow.TimeProvider);
            var timeout = timeoutMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(timeoutMs);
            var attemptCts = ctsPool.Get(timeout);
            return ExecuteWithTimeoutAsync(slotId, call, input, flow, modules, attemptCts, timeoutCode, ctsPool, acquiredSlotBulkhead, acquiredLimitBulkhead, returnAttemptCtsToPool: true);
        }

        static ValueTask<Outcome<TOut>> ExecuteWithTimeoutAsync(
            string slotId,
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            CancellationTokenSource attemptCts,
            string timeoutCode,
            CancellationTokenSourcePool ctsPool,
            BulkheadLimiter? slotBulkhead,
            BulkheadLimiter? limitBulkhead,
            bool returnAttemptCtsToPool)
        {
            CancellationTokenRegistration flowCancellationRegistration = default;
            try
            {
                if (flow.CancellationToken.CanBeCanceled)
                {
                    flowCancellationRegistration = flow.CancellationToken.UnsafeRegister(
                        static cts => ((CancellationTokenSource)cts!).Cancel(),
                        attemptCts);
                }

                var task = call.ExecuteAsync(slotId, input, flow, modules, attemptCts.Token);
                if (task.IsCompletedSuccessfully)
                {
                    flowCancellationRegistration.Dispose();
                    limitBulkhead?.Release();
                    slotBulkhead?.Release();
                    if (returnAttemptCtsToPool)
                    {
                        ctsPool.Return(attemptCts);
                    }
                    return new ValueTask<Outcome<TOut>>(task.Result);
                }

                return AwaitWithCancellationAsync(task, flow, attemptCts, timeoutCode, flowCancellationRegistration, ctsPool, slotBulkhead, limitBulkhead, returnAttemptCtsToPool);
            }
            catch (OperationCanceledException)
            {
                var isTimeout = attemptCts.IsCancellationRequested && !flow.CancellationToken.IsCancellationRequested;
                flowCancellationRegistration.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                if (returnAttemptCtsToPool)
                {
                    ctsPool.Return(attemptCts);
                }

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
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                if (returnAttemptCtsToPool)
                {
                    ctsPool.Return(attemptCts);
                }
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
                BulkheadLimiter? limitBulkhead,
                bool returnAttemptCtsToPool)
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

                    if (returnAttemptCtsToPool)
                    {
                        ctsPool.Return(attemptCts);
                    }
                }
            }
        }

        static async ValueTask<Outcome<TOut>> SetMemoAsync(ValueTask<Outcome<TOut>> task, TaskCompletionSource<Outcome<TOut>> memoTcs)
        {
            var outcome = await task.ConfigureAwait(false);
            memoTcs.TrySetResult(outcome);
            return outcome;
        }

        static async ValueTask<Outcome<TOut>> StoreCompletedMemoAsync(ValueTask<Outcome<TOut>> task, MemoStore store, string key)
        {
            var outcome = await task.ConfigureAwait(false);
            store.TryAddCompleted(key, outcome);
            return outcome;
        }

        static void FinalizeCallTelemetry(
            Activity? callActivity,
            double durationMs,
            in Outcome<TOut> outcome,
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

            RockestraTelemetry.ApplyCallStepTags(callActivity, in tags);
            RockestraTelemetry.ApplyOutcome(callActivity, outcome.Kind, outcome.Code);
            RockestraTelemetry.RecordCallMetrics(durationMs, outcome.Kind, in tags);
            callActivity?.Dispose();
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
    private readonly FlowExecution _exec;

    internal PipelineSlotInvoker(
        string flowId,
        string slotId,
        SlotGuardrails? guardrails,
        FlowContext flow,
        ModuleCatalog modules,
        FlowExecution exec)
    {
        _flowId = flowId;
        _slotId = slotId;
        _guardrails = guardrails;
        _flow = flow;
        _modules = modules;
        _exec = exec;

        guardrails?.EnsureShape(SlotShape.Pipeline<TStart, TEnd>());
    }

    public ValueTask<Outcome<TEnd>> Invoke(TStart input)
    {
        var plan = _flow.SlotPlans.Get(_flowId, _slotId) as PipelineSlotPlan<TStart, TEnd>
            ?? throw new InvalidOperationException(
                $"Slot plan type mismatch. flow_id='{_flowId}', slot_id='{_slotId}', expected='pipeline<{typeof(TStart).Name},{typeof(TEnd).Name}>'.");

        _guardrails?.EnsureMaxCallsHard(plan.StepCount);

        _flow.ExecExplainSink?.SnapshotPipelineSlot(_flowId, plan);

        return plan.ExecuteAsync(_flowId, input, _flow, _modules, _exec);
    }
}
