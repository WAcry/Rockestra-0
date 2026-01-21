namespace Rockestra.Core;

internal readonly record struct ShadowSamplingEvaluation(bool IsSampled, ExecExplainShadowReason Reason)
{
    public ExecExplainShadowDecision Decision => IsSampled ? ExecExplainShadowDecision.Sampled : ExecExplainShadowDecision.NotSampled;
}

internal static class ShadowExecution
{
    public const string NotSampledCode = OutcomeCodes.ShadowNotSampled;
    public const string BudgetExceededCode = OutcomeCodes.ShadowBudgetExceeded;
    public const string DeferredCode = OutcomeCodes.ShadowDeferred;

    public static bool IsSampled(in ShadowPolicy shadow, IFlowAttributes attrs)
        => Evaluate(in shadow, attrs).IsSampled;

    public static ShadowSamplingEvaluation Evaluate(in ShadowPolicy shadow, IFlowAttributes attrs)
    {
        if (!shadow.IsEnabled)
        {
            return new ShadowSamplingEvaluation(IsSampled: false, ExecExplainShadowReason.NotEnabled);
        }

        var sampleRate = shadow.SampleRate;

        if (sampleRate <= 0)
        {
            return new ShadowSamplingEvaluation(IsSampled: false, ExecExplainShadowReason.SampleRate0);
        }

        if (sampleRate >= 100)
        {
            return new ShadowSamplingEvaluation(IsSampled: true, ExecExplainShadowReason.SampleRate100);
        }

        if (shadow.IsDeterministic)
        {
            if (!attrs.TryGet(shadow.HashAttr, out var subject) || string.IsNullOrEmpty(subject))
            {
                return new ShadowSamplingEvaluation(IsSampled: false, ExecExplainShadowReason.MissingSubject);
            }

            var bucket = RolloutHash.ComputeBucket100(shadow.Salt, subject);
            var sampled = bucket < sampleRate;
            return new ShadowSamplingEvaluation(sampled, sampled ? ExecExplainShadowReason.DeterministicIn : ExecExplainShadowReason.DeterministicOut);
        }

        return new ShadowSamplingEvaluation(Random.Shared.Next(0, 100) < sampleRate, ExecExplainShadowReason.Random);
    }
}
