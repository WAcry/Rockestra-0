namespace Rockestra.Core;

internal sealed class ShadowCoordinator
{
    private readonly Lock _gate = new();

    private List<CancellableShadow>? _cancellable;

    private List<Task>? _engineDeferredTasks;
    private int _engineDeferredCapMs;
    private bool _hasEngineDeferredCap;

    public void Register(Task task, CancellationTokenSource shadowCts, CancellationTokenRegistration flowCancellationRegistration, int capMs)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(shadowCts);

        if (capMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capMs), capMs, "CapMs must be > 0.");
        }

        lock (_gate)
        {
            _cancellable ??= new List<CancellableShadow>(capacity: 4);
            _cancellable.Add(new CancellableShadow(task, shadowCts, flowCancellationRegistration, capMs));
        }
    }

    public ValueTask JoinOneAsync(Task task, CancellationTokenSource shadowCts, CancellationTokenRegistration flowCancellationRegistration, int capMs, FlowContext flow)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(shadowCts);
        ArgumentNullException.ThrowIfNull(flow);

        if (capMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capMs), capMs, "CapMs must be > 0.");
        }

        return JoinOneCoreAsync(task, shadowCts, flowCancellationRegistration, capMs, flow);
    }

    public ValueTask FlushAsync(FlowContext flow, int? capMsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(flow);

        if (capMsOverride is int capMs && capMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capMsOverride), capMsOverride, "CapMs must be > 0 when set.");
        }

        CancellableShadow[]? snapshot = null;

        lock (_gate)
        {
            var list = _cancellable;
            if (list is not { Count: > 0 })
            {
                return default;
            }

            snapshot = list.ToArray();
            list.Clear();
        }

        return FlushCoreAsync(snapshot, flow, capMsOverride);
    }

    public ValueTask JoinAtFlowEndAsync(FlowContext flow, CancellationTokenSource engineCts)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(engineCts);

        CancellableShadow[]? cancellableSnapshot = null;

        List<Task>? engineSnapshot = null;
        var engineCapMs = 0;
        var hasEngineCap = false;

        lock (_gate)
        {
            if (_cancellable is { Count: > 0 } cancellable)
            {
                cancellableSnapshot = cancellable.ToArray();
                cancellable.Clear();
            }

            if (_engineDeferredTasks is { Count: > 0 } engineTasks)
            {
                engineSnapshot = engineTasks;
                engineCapMs = _engineDeferredCapMs;
                hasEngineCap = _hasEngineDeferredCap;
                _engineDeferredTasks = null;
                _engineDeferredCapMs = 0;
                _hasEngineDeferredCap = false;
            }
        }

        if (cancellableSnapshot is null && engineSnapshot is null)
        {
            return default;
        }

        return JoinAtFlowEndCoreAsync(cancellableSnapshot, engineSnapshot, engineCapMs, hasEngineCap, flow, engineCts);
    }

    public void DeferEngine(Task task, int maxExtraWaitMs)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (maxExtraWaitMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExtraWaitMs), maxExtraWaitMs, "MaxExtraWaitMs must be > 0.");
        }

        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }

            return;
        }

        lock (_gate)
        {
            if (!_hasEngineDeferredCap)
            {
                _engineDeferredCapMs = maxExtraWaitMs;
                _hasEngineDeferredCap = true;
            }
            else if (_engineDeferredCapMs != maxExtraWaitMs)
            {
                throw new InvalidOperationException(
                    $"All deferred shadow tasks must use the same maxExtraWaitMs. Existing={_engineDeferredCapMs}, New={maxExtraWaitMs}.");
            }

            _engineDeferredTasks ??= new List<Task>(capacity: 4);
            _engineDeferredTasks.Add(ContinueSilently(task));
        }
    }

    private static async ValueTask JoinAtFlowEndCoreAsync(
        CancellableShadow[]? cancellableSnapshot,
        List<Task>? engineSnapshot,
        int engineCapMs,
        bool hasEngineCap,
        FlowContext flow,
        CancellationTokenSource engineCts)
    {
        if (cancellableSnapshot is not null)
        {
            await FlushCoreAsync(cancellableSnapshot, flow, capMsOverride: null).ConfigureAwait(false);
        }

        if (engineSnapshot is null || engineSnapshot.Count == 0)
        {
            return;
        }

        var all = Task.WhenAll(engineSnapshot);
        if (all.IsCompleted)
        {
            return;
        }

        if (!hasEngineCap || engineCapMs <= 0)
        {
            await all.ConfigureAwait(false);
            return;
        }

        var capMs = engineCapMs;
        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
        if (remainingMs <= 0)
        {
            capMs = 0;
        }
        else if (capMs > remainingMs)
        {
            capMs = remainingMs;
        }

        if (capMs > 0)
        {
            try
            {
                await all
                    .WaitAsync(TimeSpan.FromMilliseconds(capMs), flow.TimeProvider, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }

            if (all.IsCompleted)
            {
                return;
            }
        }

        if (!engineCts.IsCancellationRequested)
        {
            try
            {
                engineCts.Cancel();
            }
            catch
            {
            }
        }

        await all.ConfigureAwait(false);
    }

    private static async ValueTask FlushCoreAsync(CancellableShadow[] snapshot, FlowContext flow, int? capMsOverride)
    {
        var joinTasks = new Task[snapshot.Length];

        for (var i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            var capMs = capMsOverride ?? item.CapMs;
            joinTasks[i] = JoinOneCoreAsync(item.Task, item.CancellationTokenSource, item.FlowCancellationRegistration, capMs, flow).AsTask();
        }

        await Task.WhenAll(joinTasks).ConfigureAwait(false);
    }

    private static async ValueTask JoinOneCoreAsync(
        Task task,
        CancellationTokenSource shadowCts,
        CancellationTokenRegistration flowCancellationRegistration,
        int capMs,
        FlowContext flow)
    {
        try
        {
            if (!task.IsCompleted)
            {
                capMs = ApplyDeadlineClamp(flow.TimeProvider, flow.Deadline, capMs);

                var completedInCap = false;
                if (capMs > 0)
                {
                    try
                    {
                        await task
                            .WaitAsync(TimeSpan.FromMilliseconds(capMs), flow.TimeProvider, CancellationToken.None)
                            .ConfigureAwait(false);
                        completedInCap = true;
                    }
                    catch (TimeoutException)
                    {
                    }
                    catch
                    {
                        completedInCap = true;
                    }
                }

                if (!completedInCap && !task.IsCompleted)
                {
                    try
                    {
                        shadowCts.Cancel();
                    }
                    catch
                    {
                    }
                }
            }

            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            flowCancellationRegistration.Dispose();
            CancellationTokenSourcePool.Create(flow.TimeProvider).Return(shadowCts);
        }
    }

    private static int ApplyDeadlineClamp(TimeProvider timeProvider, DateTimeOffset deadline, int capMs)
    {
        var remainingMs = GetRemainingBudgetMs(timeProvider, deadline);
        if (remainingMs <= 0)
        {
            return 0;
        }

        if (capMs > remainingMs)
        {
            return remainingMs;
        }

        return capMs;
    }

    private static Task ContinueSilently(Task task)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }

            return Task.CompletedTask;
        }

        return task.ContinueWith(
            static (t, _) =>
            {
                if (t.IsFaulted)
                {
                    _ = t.Exception;
                }
            },
            state: null,
            cancellationToken: CancellationToken.None,
            continuationOptions: TaskContinuationOptions.ExecuteSynchronously,
            scheduler: TaskScheduler.Default);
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

    private readonly record struct CancellableShadow(
        Task Task,
        CancellationTokenSource CancellationTokenSource,
        CancellationTokenRegistration FlowCancellationRegistration,
        int CapMs);
}

