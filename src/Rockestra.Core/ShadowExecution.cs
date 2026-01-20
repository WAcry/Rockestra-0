namespace Rockestra.Core;

internal static class ShadowExecution
{
    public const string NotSampledCode = "shadow_not_sampled";
    public const string BudgetExceededCode = "shadow_budget_exceeded";
    public const string DeferredCode = "shadow_deferred";

    public static bool IsSampled(in ShadowPolicy shadow, IFlowAttributes attrs)
    {
        var sampleRate = shadow.SampleRate;

        if (sampleRate <= 0)
        {
            return false;
        }

        if (sampleRate >= 100)
        {
            return true;
        }

        if (shadow.IsDeterministic)
        {
            if (!attrs.TryGet(shadow.HashAttr, out var subject) || string.IsNullOrEmpty(subject))
            {
                return false;
            }

            var bucket = RolloutHash.ComputeBucket100(shadow.Salt, subject);
            return bucket < sampleRate;
        }

        return Random.Shared.Next(0, 100) < sampleRate;
    }
}
