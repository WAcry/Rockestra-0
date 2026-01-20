namespace Rockestra.Core;

internal static class GateEvaluator
{
    public static bool IsInGate(in GatePolicy gate, IFlowAttributes attrs)
    {
        if (!gate.IsEnabled)
        {
            return true;
        }

        var matches = gate.Attrs;
        for (var i = 0; i < matches.Length; i++)
        {
            var match = matches[i];
            if (!attrs.TryGet(match.Key, out var actual) || !string.Equals(actual, match.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        var rollout = gate.Rollout;
        if (!rollout.IsEnabled)
        {
            return true;
        }

        var percent = rollout.Percent;
        if (percent <= 0)
        {
            return false;
        }

        if (percent >= 100)
        {
            return true;
        }

        if (!attrs.TryGet(rollout.HashAttr, out var subject) || string.IsNullOrEmpty(subject))
        {
            return false;
        }

        var bucket = RolloutHash.ComputeBucket100(rollout.Salt, subject);
        return bucket < percent;
    }
}
