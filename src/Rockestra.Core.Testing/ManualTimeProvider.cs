using System.Collections.Generic;

namespace Rockestra.Core.Testing;

public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _lock = new();
    private readonly PriorityQueue<TimerWorkItem, long> _timers = new();
    private DateTimeOffset _utcNow;

    public ManualTimeProvider(DateTimeOffset utcNow)
    {
        if (utcNow == default)
        {
            throw new ArgumentException("UtcNow must be non-default.", nameof(utcNow));
        }

        _utcNow = utcNow;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _utcNow.UtcTicks;
        }
    }

    public void Advance(TimeSpan by)
    {
        if (by < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(by), by, "Advance duration must be >= 0.");
        }

        List<TimerWorkItem>? toFire = null;

        lock (_lock)
        {
            _utcNow = _utcNow.Add(by);

            while (_timers.TryPeek(out var workItem, out var dueTicks) && dueTicks <= _utcNow.UtcTicks)
            {
                _timers.Dequeue();

                if (!workItem.Timer.TryMarkFired(workItem.Version))
                {
                    continue;
                }

                toFire ??= new List<TimerWorkItem>(capacity: 1);
                toFire.Add(workItem);
            }
        }

        if (toFire is null)
        {
            return;
        }

        foreach (var item in toFire)
        {
            item.Timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ValidateTimeout(dueTime, nameof(dueTime));
        ValidateTimeout(period, nameof(period));

        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private void Schedule(ManualTimer timer, TimeSpan dueTime, int version)
    {
        if (dueTime == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        lock (_lock)
        {
            var dueAtTicks = checked(_utcNow.UtcTicks + dueTime.Ticks);
            _timers.Enqueue(new TimerWorkItem(timer, version), dueAtTicks);
        }
    }

    private static void ValidateTimeout(TimeSpan value, string paramName)
    {
        if (value == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "TimeSpan must be non-negative or Timeout.InfiniteTimeSpan.");
        }
    }

    private readonly record struct TimerWorkItem(ManualTimer Timer, int Version);

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _provider;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        private int _version;
        private bool _disposed;
        private bool _fired;

        public ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state)
        {
            _provider = provider;
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _ = period;

            lock (_provider._lock)
            {
                if (_disposed)
                {
                    return false;
                }

                _fired = false;
                _version++;
                var currentVersion = _version;

                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _provider.Schedule(this, dueTime, currentVersion);
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (_provider._lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _version++;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }

        public bool TryMarkFired(int version)
        {
            lock (_provider._lock)
            {
                if (_disposed || _fired || version != _version)
                {
                    return false;
                }

                _fired = true;
                return true;
            }
        }

        public void Fire() => _callback(_state);
    }
}
