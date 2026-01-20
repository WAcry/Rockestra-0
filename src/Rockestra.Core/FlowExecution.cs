namespace Rockestra.Core;

internal sealed class FlowExecution
{
    private MemoStore? _memo;
    private BulkheadStore? _bulkheads;
    private ShadowTaskStore? _shadows;

    public MemoStore Memo => _memo ??= new MemoStore();

    public BulkheadStore Bulkheads => _bulkheads ??= new BulkheadStore();

    public ShadowTaskStore Shadows => _shadows ??= new ShadowTaskStore();

    public ValueTask AwaitDeferredShadowsAsync(FlowContext flow, CancellationTokenSource engineCts)
        => _shadows is null ? default : _shadows.AwaitAsync(flow, engineCts);
}

internal sealed class BulkheadStore
{
    private readonly Lock _gate = new();
    private Dictionary<string, BulkheadLimiter>? _limiters;
    private int _getOrAddCallCount;

    public int GetOrAddCallCount => Volatile.Read(ref _getOrAddCallCount);

    public BulkheadLimiter GetOrAdd(string key, int maxConcurrency)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (maxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "MaxConcurrency must be > 0.");
        }

        lock (_gate)
        {
            _getOrAddCallCount++;
            _limiters ??= new Dictionary<string, BulkheadLimiter>(StringComparer.Ordinal);

            if (_limiters.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var limiter = new BulkheadLimiter(maxConcurrency);
            _limiters.Add(key, limiter);
            return limiter;
        }
    }
}

internal sealed class BulkheadLimiter
{
    private readonly int _max;
    private int _inflight;

    public BulkheadLimiter(int maxConcurrency)
    {
        if (maxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "MaxConcurrency must be > 0.");
        }

        _max = maxConcurrency;
    }

    public bool TryAcquire()
    {
        while (true)
        {
            var current = Volatile.Read(ref _inflight);
            if (current >= _max)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _inflight, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void Release()
    {
        var value = Interlocked.Decrement(ref _inflight);
        if (value < 0)
        {
            Interlocked.Exchange(ref _inflight, 0);
            throw new InvalidOperationException("BulkheadLimiter released more times than acquired.");
        }
    }
}

internal sealed class MemoStore
{
    private readonly Lock _gate = new();
    private Dictionary<string, object>? _entries;

    public bool TryGetTask<T>(string key, out Task<Outcome<T>> task)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_gate)
        {
            if (_entries is not null &&
                _entries.TryGetValue(key, out var boxed) &&
                boxed is Task<Outcome<T>> typed)
            {
                task = typed;
                return true;
            }
        }

        task = null!;
        return false;
    }

    public bool TryGetCompletedTask<T>(string key, out Task<Outcome<T>> task)
    {
        if (!TryGetTask<T>(key, out task))
        {
            task = null!;
            return false;
        }

        if (task.IsCompletedSuccessfully)
        {
            return true;
        }

        task = null!;
        return false;
    }

    public void TryAddCompleted<T>(string key, Outcome<T> outcome)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_gate)
        {
            _entries ??= new Dictionary<string, object>(StringComparer.Ordinal);

            if (_entries.TryGetValue(key, out var boxed))
            {
                if (boxed is Task<Outcome<T>>)
                {
                    return;
                }

                throw new InvalidOperationException($"Memo key '{key}' is already associated with a different type.");
            }

            _entries.Add(key, Task.FromResult(outcome));
        }
    }

    public TaskCompletionSource<Outcome<T>>? GetOrAddSingleflight<T>(string key, out Task<Outcome<T>> task, out bool isLeader)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_gate)
        {
            _entries ??= new Dictionary<string, object>(StringComparer.Ordinal);

            if (_entries.TryGetValue(key, out var boxed))
            {
                if (boxed is Task<Outcome<T>>)
                {
                    task = (Task<Outcome<T>>)boxed;
                    isLeader = false;
                    return null;
                }

                throw new InvalidOperationException($"Memo key '{key}' is already associated with a different type.");
            }

            var tcs = new TaskCompletionSource<Outcome<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _entries.Add(key, tcs.Task);
            task = tcs.Task;
            isLeader = true;
            return tcs;
        }
    }
}

internal sealed class ShadowTaskStore
{
    private List<Task>? _tasks;
    private int _maxExtraWaitMs;
    private bool _hasMaxExtraWaitMs;

    public void Defer(Task task, int maxExtraWaitMs)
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

        if (!_hasMaxExtraWaitMs)
        {
            _maxExtraWaitMs = maxExtraWaitMs;
            _hasMaxExtraWaitMs = true;
        }
        else if (_maxExtraWaitMs != maxExtraWaitMs)
        {
            throw new InvalidOperationException($"All deferred shadow tasks must use the same maxExtraWaitMs. Existing={_maxExtraWaitMs}, New={maxExtraWaitMs}.");
        }

        _tasks ??= new List<Task>(capacity: 4);
        _tasks.Add(ContinueSilently(task));
    }

    public ValueTask AwaitAsync(FlowContext flow, CancellationTokenSource engineCts)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(engineCts);

        var tasks = _tasks;
        if (tasks is null || tasks.Count == 0)
        {
            return default;
        }

        var all = Task.WhenAll(tasks);
        if (all.IsCompleted)
        {
            return default;
        }

        var capMs = _maxExtraWaitMs;
        if (capMs <= 0)
        {
            return default;
        }

        var remainingMs = GetRemainingBudgetMs(flow.TimeProvider, flow.Deadline);
        if (remainingMs <= 0)
        {
            capMs = 0;
        }
        else if (capMs > remainingMs)
        {
            capMs = remainingMs;
        }

        return AwaitWithCapAndCancelAsync(all, engineCts, flow.TimeProvider, capMs);

        static async ValueTask AwaitWithCapAndCancelAsync(Task all, CancellationTokenSource engineCts, TimeProvider timeProvider, int capMs)
        {
            if (capMs > 0)
            {
                try
                {
                    await all
                        .WaitAsync(TimeSpan.FromMilliseconds(capMs), timeProvider, CancellationToken.None)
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
}
