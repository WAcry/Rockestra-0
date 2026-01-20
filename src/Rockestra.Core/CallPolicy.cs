namespace Rockestra.Core;

public readonly struct CallPolicy
{
    private readonly int _timeoutMs;
    private readonly GatePolicy _gate;
    private readonly BulkheadPolicy _bulkhead;
    private readonly MemoPolicy _memo;
    private readonly RetryPolicy _retry;
    private readonly HedgePolicy _hedge;
    private readonly ShadowPolicy _shadow;

    public CallPolicy(int timeoutMs, GatePolicy gate, BulkheadPolicy bulkhead, MemoPolicy memo)
        : this(timeoutMs, gate, bulkhead, memo, retry: default, hedge: default)
    {
    }

    public CallPolicy(int timeoutMs, GatePolicy gate, BulkheadPolicy bulkhead, MemoPolicy memo, RetryPolicy retry)
        : this(timeoutMs, gate, bulkhead, memo, retry, hedge: default)
    {
    }

    public CallPolicy(int timeoutMs, GatePolicy gate, BulkheadPolicy bulkhead, MemoPolicy memo, RetryPolicy retry, HedgePolicy hedge)
        : this(timeoutMs, gate, bulkhead, memo, retry, hedge, shadow: default)
    {
    }

    public CallPolicy(int timeoutMs, GatePolicy gate, BulkheadPolicy bulkhead, MemoPolicy memo, RetryPolicy retry, HedgePolicy hedge, ShadowPolicy shadow)
    {
        if (timeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), timeoutMs, "TimeoutMs must be >= 0 (0 means unset).");
        }

        _timeoutMs = timeoutMs;
        _gate = gate;
        _bulkhead = bulkhead;
        _memo = memo;
        _retry = retry;
        _hedge = hedge;
        _shadow = shadow;
    }

    public int TimeoutMs => _timeoutMs;

    public GatePolicy Gate => _gate;

    public BulkheadPolicy Bulkhead => _bulkhead;

    public MemoPolicy Memo => _memo;

    public RetryPolicy Retry => _retry;

    public HedgePolicy Hedge => _hedge;

    public ShadowPolicy Shadow => _shadow;

    public bool HasTimeout => _timeoutMs != 0;

    public CallPolicy WithTimeoutMs(int timeoutMs) => new(timeoutMs, _gate, _bulkhead, _memo, _retry, _hedge, _shadow);
}

[Flags]
public enum RetryOn : byte
{
    None = 0,
    Timeout = 1 << 0,
    Rejected = 1 << 1,
    Fail = 1 << 2,
}

public readonly struct RetryPolicy
{
    private readonly int _maxAttempts;
    private readonly RetryOn _on;

    public RetryPolicy(int maxAttempts, RetryOn on)
    {
        if (maxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), maxAttempts, "MaxAttempts must be > 0.");
        }

        _maxAttempts = maxAttempts;
        _on = on;
    }

    public int MaxAttempts => _maxAttempts <= 0 ? 1 : _maxAttempts;

    public RetryOn On => _on;

    public bool IsEnabled => MaxAttempts > 1;

    public bool ShouldRetry(OutcomeKind kind)
        => kind switch
        {
            OutcomeKind.Timeout => (_on & RetryOn.Timeout) != 0,
            OutcomeKind.Rejected => (_on & RetryOn.Rejected) != 0,
            OutcomeKind.Fail => (_on & RetryOn.Fail) != 0,
            _ => false,
        };
}

public readonly struct HedgePolicy
{
    private readonly int _delayMs;
    private readonly int _maxHedges;

    public HedgePolicy(int delayMs, int maxHedges)
    {
        if (delayMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delayMs), delayMs, "DelayMs must be >= 0.");
        }

        if (maxHedges <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHedges), maxHedges, "MaxHedges must be > 0.");
        }

        _delayMs = delayMs;
        _maxHedges = maxHedges;
    }

    public int DelayMs => _delayMs;

    public int MaxHedges => _maxHedges;

    public bool IsEnabled => _maxHedges > 0;
}

public readonly struct ShadowPolicy
{
    private readonly int _timeoutMs;
    private readonly int _capMs;
    private readonly byte _sampleRate;
    private readonly byte _enabled;
    private readonly ShadowJoinMode _join;
    private readonly string? _hashAttr;
    private readonly string? _salt;

    public ShadowPolicy(int sampleRate, int timeoutMs, int capMs, ShadowJoinMode join)
    {
        if (sampleRate < 0 || sampleRate > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "SampleRate must be in [0,100].");
        }

        if (timeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), timeoutMs, "TimeoutMs must be >= 0 (0 means unset).");
        }

        if (capMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capMs), capMs, "CapMs must be > 0.");
        }

        if (join != ShadowJoinMode.FlowEnd && join != ShadowJoinMode.StepEnd)
        {
            throw new ArgumentOutOfRangeException(nameof(join), join, "Join must be FlowEnd or StepEnd.");
        }

        _sampleRate = (byte)sampleRate;
        _timeoutMs = timeoutMs;
        _capMs = capMs;
        _enabled = 1;
        _join = join;
        _hashAttr = null;
        _salt = null;
    }

    public ShadowPolicy(int sampleRate, int timeoutMs, int capMs, ShadowJoinMode join, string hashAttr, string salt)
    {
        if (sampleRate < 0 || sampleRate > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "SampleRate must be in [0,100].");
        }

        if (timeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), timeoutMs, "TimeoutMs must be >= 0 (0 means unset).");
        }

        if (capMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capMs), capMs, "CapMs must be > 0.");
        }

        if (join != ShadowJoinMode.FlowEnd && join != ShadowJoinMode.StepEnd)
        {
            throw new ArgumentOutOfRangeException(nameof(join), join, "Join must be FlowEnd or StepEnd.");
        }

        ArgumentException.ThrowIfNullOrEmpty(hashAttr);
        ArgumentException.ThrowIfNullOrEmpty(salt);

        _sampleRate = (byte)sampleRate;
        _timeoutMs = timeoutMs;
        _capMs = capMs;
        _enabled = 1;
        _join = join;
        _hashAttr = hashAttr;
        _salt = salt;
    }

    public int SampleRate => _sampleRate;

    public int TimeoutMs => _timeoutMs;

    public int CapMs => _capMs;

    public bool IsEnabled => _enabled != 0;

    public ShadowJoinMode Join => _join;

    public bool IsDeterministic => _hashAttr is not null && _salt is not null;

    public string HashAttr => _hashAttr ?? string.Empty;

    public string Salt => _salt ?? string.Empty;
}

public enum ShadowJoinMode : byte
{
    FlowEnd = 0,
    StepEnd = 1,
}

public readonly struct BulkheadPolicy
{
    private readonly string? _limitKey;

    public BulkheadPolicy(string? limitKey)
    {
        _limitKey = limitKey;
    }

    public string? LimitKey => _limitKey;

    public bool IsEnabled => _limitKey is not null;
}

public readonly struct MemoPolicy
{
    private readonly string? _key;
    private readonly bool _singleflight;

    public MemoPolicy(string? key, bool singleflight)
    {
        _key = key;
        _singleflight = singleflight;
    }

    public string? Key => _key;

    public bool Singleflight => _singleflight;

    public bool IsEnabled => _key is not null;
}

public readonly struct GatePolicy
{
    private readonly GateAttr[]? _attrs;
    private readonly GateRollout _rollout;

    public GatePolicy(GateAttr[]? attrs, GateRollout rollout)
    {
        _attrs = attrs;
        _rollout = rollout;
    }

    public ReadOnlySpan<GateAttr> Attrs => _attrs;

    public GateRollout Rollout => _rollout;

    public bool IsEnabled => (_attrs is { Length: > 0 }) || _rollout.IsEnabled;
}

public readonly struct GateAttr
{
    private readonly string _key;
    private readonly string _value;

    public GateAttr(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(value);

        _key = key;
        _value = value;
    }

    public string Key => _key;

    public string Value => _value;
}

public readonly struct GateRollout
{
    private readonly int _percent;
    private readonly string? _hashAttr;
    private readonly string? _salt;

    public GateRollout(int percent, string hashAttr, string salt)
    {
        if (percent < 0 || percent > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "Percent must be in [0,100].");
        }

        ArgumentException.ThrowIfNullOrEmpty(hashAttr);
        ArgumentException.ThrowIfNullOrEmpty(salt);

        _percent = percent;
        _hashAttr = hashAttr;
        _salt = salt;
    }

    private GateRollout(int percent, string? hashAttr, string? salt, byte _)
    {
        _percent = percent;
        _hashAttr = hashAttr;
        _salt = salt;
    }

    public static GateRollout Unset => new(percent: -1, hashAttr: null, salt: null, 0);

    public bool IsEnabled => _hashAttr is not null && _salt is not null;

    public int Percent => _percent;

    public string HashAttr => _hashAttr ?? string.Empty;

    public string Salt => _salt ?? string.Empty;
}
