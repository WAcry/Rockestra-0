namespace Rockestra.Core;

public readonly struct CallOutcome<T>
{
    private readonly string _callId;
    private readonly string _moduleTypeId;
    private readonly int _latencyMs;
    private readonly Outcome<T> _outcome;

    public CallOutcome(string callId, string moduleTypeId, int latencyMs, Outcome<T> outcome)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);

        if (latencyMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMs), latencyMs, "Latency must be non-negative.");
        }

        if (outcome.IsUnset)
        {
            throw new ArgumentException("Outcome must be non-Unset.", nameof(outcome));
        }

        _callId = callId;
        _moduleTypeId = moduleTypeId;
        _latencyMs = latencyMs;
        _outcome = outcome;
    }

    public string CallId => _callId;

    public string ModuleTypeId => _moduleTypeId;

    public int LatencyMs => _latencyMs;

    public Outcome<T> Outcome => _outcome;
}

