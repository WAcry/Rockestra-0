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

        var bucket = (int)(ComputeFnv1a64(rollout.Salt, subject) % 100);
        return bucket < percent;
    }

    private static ulong ComputeFnv1a64(string salt, string subject)
    {
        const ulong offset = 14695981039346656037;

        var hash = offset;
        hash = Add(hash, salt);
        hash = Add(hash, "|");
        hash = Add(hash, subject);
        return hash;
    }

    private static ulong Add(ulong hash, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            hash ^= (byte)c;
            hash *= 1099511628211;
            hash ^= (byte)(c >> 8);
            hash *= 1099511628211;
        }

        return hash;
    }
}
