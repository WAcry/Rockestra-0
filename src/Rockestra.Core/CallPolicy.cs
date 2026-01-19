namespace Rockestra.Core;

public readonly struct CallPolicy
{
    private readonly int _timeoutMs;
    private readonly GatePolicy _gate;
    private readonly BulkheadPolicy _bulkhead;
    private readonly MemoPolicy _memo;

    public CallPolicy(int timeoutMs, GatePolicy gate, BulkheadPolicy bulkhead, MemoPolicy memo)
    {
        if (timeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), timeoutMs, "TimeoutMs must be >= 0 (0 means unset).");
        }

        _timeoutMs = timeoutMs;
        _gate = gate;
        _bulkhead = bulkhead;
        _memo = memo;
    }

    public int TimeoutMs => _timeoutMs;

    public GatePolicy Gate => _gate;

    public BulkheadPolicy Bulkhead => _bulkhead;

    public MemoPolicy Memo => _memo;

    public bool HasTimeout => _timeoutMs != 0;

    public CallPolicy WithTimeoutMs(int timeoutMs) => new(timeoutMs, _gate, _bulkhead, _memo);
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
