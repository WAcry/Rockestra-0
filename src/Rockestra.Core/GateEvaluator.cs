namespace Rockestra.Core;

internal readonly record struct GateEvaluation(bool IsInGate, ExecExplainGateReason Reason)
{
    public ExecExplainGateDecision Decision => IsInGate ? ExecExplainGateDecision.In : ExecExplainGateDecision.Out;
}

internal static class GateEvaluator
{
    public static bool IsInGate(in GatePolicy gate, IFlowAttributes attrs)
        => Evaluate(in gate, attrs).IsInGate;

    public static GateEvaluation Evaluate(in GatePolicy gate, IFlowAttributes attrs)
    {
        if (!gate.IsEnabled)
        {
            return new GateEvaluation(IsInGate: true, ExecExplainGateReason.NotEnabled);
        }

        var matches = gate.Attrs;
        for (var i = 0; i < matches.Length; i++)
        {
            var match = matches[i];
            if (!attrs.TryGet(match.Key, out var actual) || !string.Equals(actual, match.Value, StringComparison.Ordinal))
            {
                return new GateEvaluation(IsInGate: false, ExecExplainGateReason.AttrsMismatch);
            }
        }

        var rollout = gate.Rollout;
        if (!rollout.IsEnabled)
        {
            return new GateEvaluation(IsInGate: true, ExecExplainGateReason.AttrsMatch);
        }

        var percent = rollout.Percent;
        if (percent <= 0)
        {
            return new GateEvaluation(IsInGate: false, ExecExplainGateReason.RolloutPercent0);
        }

        if (percent >= 100)
        {
            return new GateEvaluation(IsInGate: true, ExecExplainGateReason.RolloutPercent100);
        }

        if (!attrs.TryGet(rollout.HashAttr, out var subject) || string.IsNullOrEmpty(subject))
        {
            return new GateEvaluation(IsInGate: false, ExecExplainGateReason.RolloutSubjectMissing);
        }

        var bucket = RolloutHash.ComputeBucket100(rollout.Salt, subject);
        var isInGate = bucket < percent;
        return new GateEvaluation(isInGate, isInGate ? ExecExplainGateReason.RolloutIn : ExecExplainGateReason.RolloutOut);
    }
}
