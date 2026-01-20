using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Rockestra.Core;

internal sealed class CancellationTokenSourcePool
{
    private static readonly CancellationTokenSourcePool SystemInstance = new(TimeProvider.System);
    private static readonly ConditionalWeakTable<TimeProvider, CancellationTokenSourcePool> Pools = new();

    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentQueue<CancellationTokenSource> _queue = new();
    private CancellationTokenSource? _fastItem;

    private CancellationTokenSourcePool(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public static CancellationTokenSourcePool Create(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (ReferenceEquals(timeProvider, TimeProvider.System))
        {
            return SystemInstance;
        }

        return Pools.GetValue(timeProvider, static provider => new CancellationTokenSourcePool(provider));
    }

    public CancellationTokenSource Get(TimeSpan timeout)
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _fastItem, null);
        if (cts is null && !_queue.TryDequeue(out cts))
        {
            cts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _timeProvider);
        }

        if (timeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(timeout);
        }

        return cts;
    }

    public void Return(CancellationTokenSource cts)
    {
        ArgumentNullException.ThrowIfNull(cts);

        if (!cts.TryReset())
        {
            cts.Dispose();
            return;
        }

        if (Interlocked.CompareExchange(ref _fastItem, cts, null) is null)
        {
            return;
        }

        _queue.Enqueue(cts);
    }
}
