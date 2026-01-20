namespace Rockestra.Core;

public static class PipelineSlotPlan
{
    public static Builder<TStart, TStart> Create<TStart>(string slotId, int maxConcurrency = 0)
        => new(
            slotId,
            maxConcurrency,
            stepCount: 0,
            executor: static (input, _, _, _) => new ValueTask<Outcome<TStart>>(Outcome<TStart>.Ok(input)),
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
                (input, flow, modules, exec) => ExecuteRequiredAsync<TStart, TCurrent, TArgs, TNext>(
                    prev,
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
                (input, flow, modules, exec) => ExecuteOptionalAsync(
                    prev,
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
        var prevTask = prev(input, flow, modules, exec);

        if (prevTask.IsCompletedSuccessfully)
        {
            var prevOutcome = prevTask.Result;
            if (!prevOutcome.IsOk)
            {
                return new ValueTask<Outcome<TNext>>(OutcomeMapper.Propagate<TCurrent, TNext>(prevOutcome));
            }

            return ExecuteStepAsync<TArgs, TCurrent, TNext>(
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
                exec);
        }

        return AwaitPrevAndExecuteAsync(prevTask, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, flow, modules, exec);

        static async ValueTask<Outcome<TNext>> AwaitPrevAndExecuteAsync(
            ValueTask<Outcome<TCurrent>> prevTask,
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
                return OutcomeMapper.Propagate<TCurrent, TNext>(prevOutcome);
            }

            return await ExecuteStepAsync<TArgs, TCurrent, TNext>(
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
                .ConfigureAwait(false);
        }
    }

    private static ValueTask<Outcome<TCurrent>> ExecuteOptionalAsync<TStart, TCurrent, TArgs>(
        PipelineExecutor<TStart, TCurrent> prev,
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
        var prevTask = prev(input, flow, modules, exec);

        if (prevTask.IsCompletedSuccessfully)
        {
            var prevOutcome = prevTask.Result;
            if (!prevOutcome.IsOk || !enabled)
            {
                return new ValueTask<Outcome<TCurrent>>(prevOutcome);
            }

            return ExecuteStepAsync<TArgs, TCurrent, TCurrent>(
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
                exec);
        }

        return AwaitPrevAndExecuteAsync(prevTask, enabled, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, flow, modules, exec);

        static async ValueTask<Outcome<TCurrent>> AwaitPrevAndExecuteAsync(
            ValueTask<Outcome<TCurrent>> prevTask,
            bool enabled,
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
                return prevOutcome;
            }

            return await ExecuteStepAsync<TArgs, TCurrent, TCurrent>(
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
                .ConfigureAwait(false);
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteStepAsync<TArgs, TIn, TOut>(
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
        if (policy.Gate.IsEnabled && !GateEvaluator.IsInGate(policy.Gate, FlowAttributesProvider.Get(flow)))
        {
            if (typeof(TIn) == typeof(TOut))
            {
                var value = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);
                return new ValueTask<Outcome<TOut>>(inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(value) : Outcome<TOut>.Ok(value));
            }

            return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Skipped("gate_out"));
        }

        var shadow = policy.Shadow;
        var isShadow = shadow.IsEnabled;
        if (isShadow && !ShadowExecution.IsSampled(shadow))
        {
            if (typeof(TIn) == typeof(TOut))
            {
                var value = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);
                return new ValueTask<Outcome<TOut>>(inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(value) : Outcome<TOut>.Ok(value));
            }

            return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Skipped(ShadowExecution.NotSampledCode));
        }

        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
        if (remainingMs <= 0)
        {
            if (isShadow)
            {
                if (typeof(TIn) == typeof(TOut))
                {
                    var value = System.Runtime.CompilerServices.Unsafe.As<TIn, TOut>(ref input);
                    return new ValueTask<Outcome<TOut>>(inputKind == OutcomeKind.Fallback ? Outcome<TOut>.Fallback(value) : Outcome<TOut>.Ok(value));
                }

                return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Skipped(ShadowExecution.BudgetExceededCode));
            }

            return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Skipped("deadline_exceeded"));
        }

        var desiredTimeoutMs = (isShadow && shadow.TimeoutMs > 0) ? shadow.TimeoutMs : policy.TimeoutMs;

        if (policy.Memo.IsEnabled)
        {
            var memoKey = policy.Memo.Key ?? string.Empty;

            if (policy.Memo.Singleflight)
            {
                if (exec.Memo.TryGetTask<TOut>(memoKey, out var memoTask))
                {
                    return new ValueTask<Outcome<TOut>>(memoTask);
                }

                var memoTcs = exec.Memo.GetOrAddSingleflight<TOut>(memoKey, out memoTask, out var isLeader);
                if (!isLeader)
                {
                    return new ValueTask<Outcome<TOut>>(memoTask);
                }

                return ExecuteAndSetMemoAsync(memoTcs!, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
            }

            if (exec.Memo.TryGetCompletedTask<TOut>(memoKey, out var completedTask))
            {
                return new ValueTask<Outcome<TOut>>(completedTask);
            }

            var outcomeTask = ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                exec.Memo.TryAddCompleted(memoKey, outcome);
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            return ExecuteAndStoreCompletedMemoAsync(outcomeTask, exec.Memo, memoKey);
        }

        return ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
    }

    private static async ValueTask<Outcome<TOut>> ExecuteAndSetMemoAsync<TArgs, TIn, TOut>(
        TaskCompletionSource<Outcome<TOut>> memoTcs,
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
        var outcome = await ExecuteCoreWithRetryAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs)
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
        if (policy.Hedge.IsEnabled)
        {
            if (policy.Retry.IsEnabled)
            {
                return ExecuteCoreWithRetryAndHedgeAsync<TArgs, TIn, TOut>(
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
        var task = ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
        if (!task.IsCompletedSuccessfully)
        {
            return AwaitRetryAsync(task, attempt, maxAttempts, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec);
        }

        var outcome = task.Result;
        if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
        {
            return new ValueTask<Outcome<TOut>>(outcome);
        }

        while (true)
        {
            remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
            if (remainingMs <= 0)
            {
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            attempt++;

            task = ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs);
            if (!task.IsCompletedSuccessfully)
            {
                return AwaitRetryAsync(task, attempt, maxAttempts, slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec);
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

            while (true)
            {
                if (outcome.IsOk || attempt >= maxAttempts || !policy.Retry.ShouldRetry(outcome.Kind))
                {
                    return outcome;
                }

                var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                if (remainingMs <= 0)
                {
                    return outcome;
                }

                attempt++;
                outcome = await ExecuteCoreAsync<TArgs, TIn, TOut>(slotId, slotMaxConcurrency, stepId, moduleTypeId, args, policy, desiredTimeoutMs, input, flow, modules, exec, remainingMs)
                    .ConfigureAwait(false);
            }
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteCoreWithRetryAndHedgeAsync<TArgs, TIn, TOut>(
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

            var attemptsLaunched = 1;
            var hedgesStarted = 0;
            var lastOutcome = default(Outcome<TOut>);

            using var delayCts = new CancellationTokenSource();
            var delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), flow.TimeProvider, delayCts.Token);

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
                                var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                                if (remainingMs > 0 && attemptsLaunched < maxAttemptsTotal)
                                {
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
                                delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), flow.TimeProvider, delayCts.Token);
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
                        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                        if (remainingMs > 0)
                        {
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
                        attemptsLaunched++;
                    }
                }
            }

            delayCts.Cancel();
            return lastOutcome;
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
    }

    private static ValueTask<Outcome<TOut>> ExecuteCoreWithHedgeAsync<TArgs, TIn, TOut>(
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
            return new ValueTask<Outcome<TOut>>(firstTask.Result);
        }

        return AwaitHedgesAsync(firstTask, firstAttemptCts);

        async ValueTask<Outcome<TOut>> AwaitHedgesAsync(Task<Outcome<TOut>> firstTask, CancellationTokenSource? firstAttemptCts)
        {
            var tasks = new List<Task<Outcome<TOut>>>(capacity: maxHedges + 1) { firstTask };
            var ctss = new List<CancellationTokenSource?>(capacity: maxHedges + 1) { firstAttemptCts };

            using var delayCts = new CancellationTokenSource();
            var delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), flow.TimeProvider, delayCts.Token);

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
                        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
                        if (remainingMs > 0)
                        {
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
                            hedgesStarted++;
                        }
                        else
                        {
                            hedgesStarted = maxHedges;
                        }

                        if (hedgesStarted < maxHedges && !flow.CancellationToken.IsCancellationRequested)
                        {
                            delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), flow.TimeProvider, delayCts.Token);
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
        BulkheadLimiter? slotBulkhead = null;
        BulkheadLimiter? limitBulkhead = null;

        if (slotMaxConcurrency > 0)
        {
            slotBulkhead = exec.Bulkheads.GetOrAdd($"slot:{slotId}", slotMaxConcurrency);
            if (!slotBulkhead.TryAcquire())
            {
                return (Task.FromResult(Outcome<TOut>.Rejected("bulkhead_rejected")), AttemptCts: null);
            }

            var limitKey = policy.Bulkhead.LimitKey;
            if (limitKey is not null)
            {
                limitBulkhead = exec.Bulkheads.GetOrAdd($"limit:{limitKey}", slotMaxConcurrency);
                if (!limitBulkhead.TryAcquire())
                {
                    slotBulkhead.Release();
                    return (Task.FromResult(Outcome<TOut>.Rejected("bulkhead_rejected")), AttemptCts: null);
                }
            }
        }

        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(flow.CancellationToken);

        try
        {
            var entry = modules.Get<TArgs, TIn, TOut>(moduleTypeId);

            var ctx = new ModuleContext<TArgs, TIn>(
                callId: stepId,
                moduleTypeId,
                args,
                input,
                flow,
                attemptCts.Token);

            var task = entry.ExecuteAsync(ctx);
            if (task.IsCompletedSuccessfully)
            {
                attemptCts.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                return (Task.FromResult(task.Result), AttemptCts: null);
            }

            return (AwaitWithTimeoutAsync(task, attemptCts, flow.TimeProvider, timeoutMs, timeoutCode, slotBulkhead, limitBulkhead).AsTask(), attemptCts);
        }
        catch (OperationCanceledException)
        {
            var isCanceled = attemptCts.IsCancellationRequested;
            attemptCts.Dispose();
            limitBulkhead?.Release();
            slotBulkhead?.Release();

            return (Task.FromResult(
                isCanceled
                    ? Outcome<TOut>.Canceled()
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation)), AttemptCts: null);
        }
        catch (Exception)
        {
            attemptCts.Dispose();
            limitBulkhead?.Release();
            slotBulkhead?.Release();
            return (Task.FromResult(Outcome<TOut>.Fail(ErrorCodes.UnhandledException)), AttemptCts: null);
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
        BulkheadLimiter? slotBulkhead = null;
        BulkheadLimiter? limitBulkhead = null;

        if (slotMaxConcurrency > 0)
        {
            slotBulkhead = exec.Bulkheads.GetOrAdd($"slot:{slotId}", slotMaxConcurrency);
            if (!slotBulkhead.TryAcquire())
            {
                return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected("bulkhead_rejected"));
            }

            var limitKey = policy.Bulkhead.LimitKey;
            if (limitKey is not null)
            {
                limitBulkhead = exec.Bulkheads.GetOrAdd($"limit:{limitKey}", slotMaxConcurrency);
                if (!limitBulkhead.TryAcquire())
                {
                    slotBulkhead.Release();
                    return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Rejected("bulkhead_rejected"));
                }
            }
        }

        var (effectiveTimeoutMs, timeoutCode) = ComputeEffectiveTimeoutMs(desiredTimeoutMs, remainingMs);
        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(flow.CancellationToken);

        try
        {
            var entry = modules.Get<TArgs, TIn, TOut>(moduleTypeId);

            var ctx = new ModuleContext<TArgs, TIn>(
                callId: stepId,
                moduleTypeId,
                args,
                input,
                flow,
                attemptCts.Token);

            var task = entry.ExecuteAsync(ctx);
            if (task.IsCompletedSuccessfully)
            {
                attemptCts.Dispose();
                limitBulkhead?.Release();
                slotBulkhead?.Release();
                return new ValueTask<Outcome<TOut>>(task.Result);
            }

            return AwaitWithTimeoutAsync(task, attemptCts, flow.TimeProvider, effectiveTimeoutMs, timeoutCode, slotBulkhead, limitBulkhead);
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
            return (remainingMs, "deadline_timeout");
        }

        return (desiredTimeoutMs, "timeout");
    }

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

    internal ValueTask<Outcome<TEnd>> ExecuteAsync(TStart input, FlowContext flow, ModuleCatalog modules, FlowExecution exec)
        => _executor(input, flow, modules, exec);
}

internal delegate ValueTask<Outcome<TOut>> PipelineExecutor<in TIn, TOut>(TIn input, FlowContext flow, ModuleCatalog modules, FlowExecution exec);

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
