namespace Rockestra.Core;

public readonly struct UserEvidenceBuffer
{
    private readonly FlowContext? _flow;
    private readonly string? _slotId;
    private readonly string? _nodeId;
    private readonly ExecExplainNodeKind _nodeKind;

    internal UserEvidenceBuffer(FlowContext flow, string slotId, string nodeId, ExecExplainNodeKind nodeKind)
    {
        _flow = flow;
        _slotId = slotId;
        _nodeId = nodeId;
        _nodeKind = nodeKind;
    }

    public bool TryAdd(string key, string? value)
    {
        if (_flow is null || _slotId is null || _nodeId is null)
        {
            return false;
        }

        var sink = _flow.ExecExplainSink;
        if (sink is null)
        {
            return false;
        }

        return sink.TryRecordUserEvidence(_slotId, _nodeId, _nodeKind, key, ExecExplainUserEvidenceValue.FromString(value));
    }

    public bool TryAdd(string key, int value)
        => TryAdd(key, (long)value);

    public bool TryAdd(string key, long value)
    {
        if (_flow is null || _slotId is null || _nodeId is null)
        {
            return false;
        }

        var sink = _flow.ExecExplainSink;
        if (sink is null)
        {
            return false;
        }

        return sink.TryRecordUserEvidence(_slotId, _nodeId, _nodeKind, key, ExecExplainUserEvidenceValue.FromInt64(value));
    }

    public bool TryAdd(string key, double value)
    {
        if (_flow is null || _slotId is null || _nodeId is null)
        {
            return false;
        }

        var sink = _flow.ExecExplainSink;
        if (sink is null)
        {
            return false;
        }

        return sink.TryRecordUserEvidence(_slotId, _nodeId, _nodeKind, key, ExecExplainUserEvidenceValue.FromDouble(value));
    }

    public bool TryAdd(string key, bool value)
    {
        if (_flow is null || _slotId is null || _nodeId is null)
        {
            return false;
        }

        var sink = _flow.ExecExplainSink;
        if (sink is null)
        {
            return false;
        }

        return sink.TryRecordUserEvidence(_slotId, _nodeId, _nodeKind, key, ExecExplainUserEvidenceValue.FromBoolean(value));
    }
}

