namespace Rockestra.Core;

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
        if (calls.Length == 0)
        {
            return new ValueTask<CallOutcome<TOut>[]>(results);
        }

        ValueTask[]? pending = null;
        var pendingCount = 0;
        var time = _flow.TimeProvider;
        var attrs = FlowAttributesProvider.Get(_flow);
        BulkheadStore? bulkheads = null;
        BulkheadLimiter? slotBulkheadLimiter = null;
        string? slotBulkheadKey = null;

        string? firstLimitKey = null;
        BulkheadLimiter? firstLimitBulkheadLimiter = null;
        Dictionary<string, BulkheadLimiter>? limitKeyToLimiter = null;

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

            var policy = call.Policy;

            if (policy.Gate.IsEnabled && !GateEvaluator.IsInGate(policy.Gate, attrs))
            {
                results[i] = new CallOutcome<TOut>(
                    call.CallId,
                    call.ModuleTypeId,
                    latencyMs: 0,
                    Outcome<TOut>.Skipped("gate_out"));
                continue;
            }

            var shadow = policy.Shadow;
            var isShadow = shadow.IsEnabled;
            if (isShadow && !ShadowExecution.IsSampled(shadow))
            {
                results[i] = new CallOutcome<TOut>(
                    call.CallId,
                    call.ModuleTypeId,
                    latencyMs: 0,
                    Outcome<TOut>.Skipped(ShadowExecution.NotSampledCode));
                continue;
            }

            var remainingMs = GetRemainingBudgetMs(time, _flow.Deadline);
            if (remainingMs <= 0)
            {
                results[i] = new CallOutcome<TOut>(
                    call.CallId,
                    call.ModuleTypeId,
                    latencyMs: 0,
                    Outcome<TOut>.Skipped(isShadow ? ShadowExecution.BudgetExceededCode : "deadline_exceeded"));
                continue;
            }

            var desiredTimeoutMs = (isShadow && shadow.TimeoutMs > 0) ? shadow.TimeoutMs : policy.TimeoutMs;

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
                        var memoStartTimestamp = time.GetTimestamp();
                        var memoOutcomeTask = new ValueTask<Outcome<TOut>>(memoTask);

                        if (memoOutcomeTask.IsCompletedSuccessfully)
                        {
                            results[i] = new CallOutcome<TOut>(
                                call.CallId,
                                call.ModuleTypeId,
                                latencyMs: (int)time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds,
                                memoOutcomeTask.Result);
                            continue;
                        }

                        pending ??= new ValueTask[calls.Length];
                        pending[pendingCount++] = AwaitAndSetAsync(
                            results,
                            index: i,
                            call.CallId,
                            call.ModuleTypeId,
                            memoStartTimestamp,
                            memoOutcomeTask,
                            time);
                        continue;
                    }

                    memoTcs = _exec.Memo.GetOrAddSingleflight<TOut>(memoKey, out memoTask, out var isLeader);
                    if (!isLeader)
                    {
                        var memoStartTimestamp = time.GetTimestamp();
                        var memoOutcomeTask = new ValueTask<Outcome<TOut>>(memoTask);

                        if (memoOutcomeTask.IsCompletedSuccessfully)
                        {
                            results[i] = new CallOutcome<TOut>(
                                call.CallId,
                                call.ModuleTypeId,
                                latencyMs: (int)time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds,
                                memoOutcomeTask.Result);
                            continue;
                        }

                        pending ??= new ValueTask[calls.Length];
                        pending[pendingCount++] = AwaitAndSetAsync(
                            results,
                            index: i,
                            call.CallId,
                            call.ModuleTypeId,
                            memoStartTimestamp,
                            memoOutcomeTask,
                            time);
                        continue;
                    }
                }
                else if (_exec.Memo.TryGetCompletedTask<TOut>(memoKey, out var memoTask))
                {
                    var memoStartTimestamp = time.GetTimestamp();
                    results[i] = new CallOutcome<TOut>(
                        call.CallId,
                        call.ModuleTypeId,
                        latencyMs: (int)time.GetElapsedTime(memoStartTimestamp).TotalMilliseconds,
                        memoTask.Result);
                    continue;
                }
                else
                {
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

            var outcomeTask = ExecuteWithRetryAsync(call, input, _flow, _modules, policy, desiredTimeoutMs, remainingMs, attemptSlotBulkheadLimiter, attemptLimitBulkheadLimiter, time);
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

                results[i] = new CallOutcome<TOut>(
                    call.CallId,
                    call.ModuleTypeId,
                    latencyMs: (int)time.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    outcome);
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
                return (remainingMs, "deadline_timeout");
            }

            return (desiredTimeoutMs, "timeout");
        }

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

        static void CancelOtherAttempts(
            List<Task<Outcome<TOut>>> tasks,
            List<CancellationTokenSource?> ctss,
            Task<Outcome<TOut>> winner)
        {
            for (var i = 0; i < tasks.Count; i++)
            {
                if (ReferenceEquals(tasks[i], winner))
                {
                    continue;
                }

                var cts = ctss[i];
                if (cts is null)
                {
                    continue;
                }

                TryCancelNoThrow(cts);
            }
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
                    return (Task.FromResult(Outcome<TOut>.Rejected("bulkhead_rejected")), AttemptCts: null);
                }

                acquiredSlotBulkhead = slotBulkheadLimiter;
            }

            if (limitBulkheadLimiter is not null)
            {
                if (!limitBulkheadLimiter.TryAcquire())
                {
                    acquiredSlotBulkhead?.Release();
                    return (Task.FromResult(Outcome<TOut>.Rejected("bulkhead_rejected")), AttemptCts: null);
                }

                acquiredLimitBulkhead = limitBulkheadLimiter;
            }

            var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(flow.CancellationToken);

            var task = ExecuteWithTimeoutAsync(
                call,
                input,
                flow,
                modules,
                attemptCts,
                timeoutMs,
                timeoutCode,
                acquiredSlotBulkhead,
                acquiredLimitBulkhead);

            if (task.IsCompletedSuccessfully)
            {
                return (Task.FromResult(task.Result), AttemptCts: null);
            }

            return (task.AsTask(), attemptCts);
        }

        static ValueTask<Outcome<TOut>> ExecuteWithHedgeAsync(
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

            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            var (firstTask, firstAttemptCts) = StartAttempt(call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

            if (firstTask.IsCompletedSuccessfully)
            {
                return new ValueTask<Outcome<TOut>>(firstTask.Result);
            }

            return AwaitHedgesAsync(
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

                using var delayCts = new CancellationTokenSource();
                var delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), time, delayCts.Token);

                var hedgesStarted = 0;
                var lastOutcome = default(Outcome<TOut>);

                while (tasks.Count > 0)
                {
                    Task<Outcome<TOut>> completedAttempt;

                    if (hedgesStarted < maxHedges && !flow.CancellationToken.IsCancellationRequested)
                    {
                        var anyAttempt = Task.WhenAny(tasks);
                        var completed = await Task.WhenAny(anyAttempt, delayTask).ConfigureAwait(false);
                        if (completed == delayTask)
                        {
                            var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                            if (remainingMs > 0)
                            {
                                var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                                var (task, attemptCts) = StartAttempt(call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

                                tasks.Add(task);
                                ctss.Add(attemptCts);
                                hedgesStarted++;
                            }
                            else
                            {
                                hedgesStarted = maxHedges;
                            }

                            if (hedgesStarted < maxHedges && !flow.CancellationToken.IsCancellationRequested)
                            {
                                delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), time, delayCts.Token);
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
                    lastOutcome = outcome;

                    if (outcome.IsOk)
                    {
                        delayCts.Cancel();
                        CancelOtherAttempts(tasks, ctss, completedAttempt);
                        return outcome;
                    }

                    var index = tasks.IndexOf(completedAttempt);
                    if (index >= 0)
                    {
                        tasks.RemoveAt(index);
                        ctss.RemoveAt(index);
                    }
                }

                delayCts.Cancel();
                return lastOutcome;
            }
        }

        static ValueTask<Outcome<TOut>> ExecuteWithRetryAndHedgeAsync(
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

            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            var (firstTask, firstAttemptCts) = StartAttempt(call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

            return AwaitAttemptsAsync(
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

                var attemptsLaunched = 1;
                var hedgesStarted = 0;
                var lastOutcome = default(Outcome<TOut>);

                using var delayCts = new CancellationTokenSource();
                var delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), time, delayCts.Token);

                while (tasks.Count > 0)
                {
                    Task<Outcome<TOut>> completedAttempt;

                    if (hedgesStarted < maxHedges &&
                        attemptsLaunched < maxAttemptsTotal &&
                        !flow.CancellationToken.IsCancellationRequested)
                    {
                        var anyAttempt = Task.WhenAny(tasks);
                        var completed = await Task.WhenAny(anyAttempt, delayTask).ConfigureAwait(false);
                        if (completed == delayTask)
                        {
                            if (anyAttempt.IsCompleted)
                            {
                                completedAttempt = await anyAttempt.ConfigureAwait(false);
                            }
                            else
                            {
                                var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                                if (remainingMs > 0 && attemptsLaunched < maxAttemptsTotal)
                                {
                                    var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                                    var (task, attemptCts) = StartAttempt(call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

                                    tasks.Add(task);
                                    ctss.Add(attemptCts);
                                    hedgesStarted++;
                                    attemptsLaunched++;
                                }
                                else
                                {
                                    hedgesStarted = maxHedges;
                                }

                                if (hedgesStarted < maxHedges &&
                                    attemptsLaunched < maxAttemptsTotal &&
                                    !flow.CancellationToken.IsCancellationRequested)
                                {
                                    delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), time, delayCts.Token);
                                }

                                continue;
                            }
                        }
                        else
                        {
                            completedAttempt = await anyAttempt.ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        completedAttempt = await Task.WhenAny(tasks).ConfigureAwait(false);
                    }

                    var outcome = await completedAttempt.ConfigureAwait(false);
                    lastOutcome = outcome;

                    if (outcome.IsOk)
                    {
                        delayCts.Cancel();
                        CancelOtherAttempts(tasks, ctss, completedAttempt);
                        return outcome;
                    }

                    var index = tasks.IndexOf(completedAttempt);
                    if (index >= 0)
                    {
                        tasks.RemoveAt(index);
                        ctss.RemoveAt(index);
                    }

                    if (attemptsLaunched < maxAttemptsTotal &&
                        policy.Retry.IsEnabled &&
                        policy.Retry.ShouldRetry(outcome.Kind) &&
                        !flow.CancellationToken.IsCancellationRequested)
                    {
                        var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                        if (remainingMs > 0)
                        {
                            var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                            var (task, attemptCts) = StartAttempt(call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

                            tasks.Add(task);
                            ctss.Add(attemptCts);
                            attemptsLaunched++;
                        }
                    }
                }

                delayCts.Cancel();
                return lastOutcome;
            }
        }

        static ValueTask<Outcome<TOut>> ExecuteWithRetryAsync(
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
            if (policy.Hedge.IsEnabled)
            {
                if (policy.Retry.IsEnabled)
                {
                    return ExecuteWithRetryAndHedgeAsync(call, input, flow, modules, policy, desiredTimeoutMs, remainingMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
                }

                return ExecuteWithHedgeAsync(call, input, flow, modules, policy, desiredTimeoutMs, remainingMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
            }

            var maxAttempts = policy.Retry.MaxAttempts;

            var attempt = 1;
            var (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
            var task = ExecuteAttemptWithBulkheadsAsync(call, input, flow, modules, effectiveTimeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);

            if (maxAttempts <= 1)
            {
                return task;
            }

            if (!task.IsCompletedSuccessfully)
            {
                return AwaitRetryAsync(task, attempt, maxAttempts, call, input, flow, modules, policy, desiredTimeoutMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
            }

            var outcome = task.Result;
            if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
            {
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            while (true)
            {
                remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                if (remainingMs <= 0)
                {
                    return new ValueTask<Outcome<TOut>>(outcome);
                }

                attempt++;
                (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);

                task = ExecuteAttemptWithBulkheadsAsync(call, input, flow, modules, effectiveTimeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter);
                if (!task.IsCompletedSuccessfully)
                {
                    return AwaitRetryAsync(task, attempt, maxAttempts, call, input, flow, modules, policy, desiredTimeoutMs, slotBulkheadLimiter, limitBulkheadLimiter, time);
                }

                outcome = task.Result;

                if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
                {
                    return new ValueTask<Outcome<TOut>>(outcome);
                }
            }

            static async ValueTask<Outcome<TOut>> AwaitRetryAsync(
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

                while (true)
                {
                    if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
                    {
                        return outcome;
                    }

                    var remainingMs = GetRemainingBudgetMs(time, flow.Deadline);
                    if (remainingMs <= 0)
                    {
                        return outcome;
                    }

                    attempt++;

                    var (timeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
                    outcome = await ExecuteAttemptWithBulkheadsAsync(call, input, flow, modules, timeoutMs, timeoutCode, slotBulkheadLimiter, limitBulkheadLimiter)
                        .ConfigureAwait(false);
                }
            }
        }

        static ValueTask<Outcome<TOut>> ExecuteAttemptWithBulkheadsAsync(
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
                    return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected("bulkhead_rejected"));
                }

                acquiredSlotBulkhead = slotBulkheadLimiter;
            }

            if (limitBulkheadLimiter is not null)
            {
                if (!limitBulkheadLimiter.TryAcquire())
                {
                    acquiredSlotBulkhead?.Release();
                    return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected("bulkhead_rejected"));
                }

                acquiredLimitBulkhead = limitBulkheadLimiter;
            }

            var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(flow.CancellationToken);
            return ExecuteWithTimeoutAsync(call, input, flow, modules, attemptCts, timeoutMs, timeoutCode, acquiredSlotBulkhead, acquiredLimitBulkhead);
        }

        static ValueTask<Outcome<TOut>> ExecuteWithTimeoutAsync(
            IParallelSlotCall<TIn, TOut> call,
            TIn input,
            FlowContext flow,
            ModuleCatalog modules,
            CancellationTokenSource attemptCts,
            int timeoutMs,
            string timeoutCode,
            BulkheadLimiter? slotBulkhead,
            BulkheadLimiter? limitBulkhead)
        {
            try
            {
                var task = call.ExecuteAsync(input, flow, modules, attemptCts.Token);
                if (task.IsCompletedSuccessfully)
                {
                    attemptCts.Dispose();
                    limitBulkhead?.Release();
                    slotBulkhead?.Release();
                    return new ValueTask<Outcome<TOut>>(task.Result);
                }

                return AwaitWithTimeoutAsync(task, attemptCts, flow.TimeProvider, timeoutMs, timeoutCode, slotBulkhead, limitBulkhead);
            }
            catch (OperationCanceledException)
            {
                var isCanceled = attemptCts.IsCancellationRequested;
                attemptCts.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();

                return new ValueTask<Outcome<TOut>>(
                    isCanceled
                        ? Outcome<TOut>.Canceled()
                        : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation));
            }
            catch (Exception)
            {
                attemptCts.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Fail(ErrorCodes.UnhandledException));
            }

            static async ValueTask<Outcome<TOut>> AwaitWithTimeoutAsync(
                ValueTask<Outcome<TOut>> task,
                CancellationTokenSource attemptCts,
                TimeProvider timeProvider,
                int timeoutMs,
                string timeoutCode,
                BulkheadLimiter? slotBulkhead,
                BulkheadLimiter? limitBulkhead)
            {
                var disposeAttemptCtsInFinally = true;
                try
                {
                    var moduleTask = task.AsTask();
                    var completed = await Task.WhenAny(
                            moduleTask,
                            Task.Delay(TimeSpan.FromMilliseconds(timeoutMs), timeProvider, CancellationToken.None))
                        .ConfigureAwait(false);
                    if (completed == moduleTask)
                    {
                        return await moduleTask.ConfigureAwait(false);
                    }

                    attemptCts.Cancel();
                    disposeAttemptCtsInFinally = false;

                    _ = moduleTask.ContinueWith(
                        static (t, state) =>
                        {
                            if (t.IsFaulted)
                            {
                                _ = t.Exception;
                            }

                            ((CancellationTokenSource)state!).Dispose();
                        },
                        attemptCts,
                        TaskContinuationOptions.ExecuteSynchronously);
                    return Outcome<TOut>.Timeout(timeoutCode);
                }
                catch (OperationCanceledException)
                {
                    return attemptCts.IsCancellationRequested
                        ? Outcome<TOut>.Canceled()
                        : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation);
                }
                catch (Exception)
                {
                    return Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
                }
                finally
                {
                    limitBulkhead?.Release();
                    slotBulkhead?.Release();

                    if (disposeAttemptCtsInFinally)
                    {
                        attemptCts.Dispose();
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

        return plan.ExecuteAsync(input, _flow, _modules, _exec);
    }
}
