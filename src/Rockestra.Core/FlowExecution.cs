namespace Rockestra.Core;

using System.Diagnostics;

internal sealed class FlowExecution
{
    public FlowExecution(in ActivityContext traceParentContext)
    {
        TraceParentContext = traceParentContext;
    }

    public ActivityContext TraceParentContext { get; }

    private MemoStore? _memo;
    private BulkheadStore? _bulkheads;
    private ShadowCoordinator? _shadows;

    public MemoStore Memo => _memo ??= new MemoStore();

    public BulkheadStore Bulkheads => _bulkheads ??= new BulkheadStore();

    public ShadowCoordinator Shadows => _shadows ??= new ShadowCoordinator();

    public ValueTask JoinShadowsAtFlowEndAsync(FlowContext flow, CancellationTokenSource engineCts)
        => _shadows is null ? default : _shadows.JoinAtFlowEndAsync(flow, engineCts);

    public ValueTask FlushShadowsAsync(FlowContext flow, int? capMsOverride)
        => _shadows is null ? default : _shadows.FlushAsync(flow, capMsOverride);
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
