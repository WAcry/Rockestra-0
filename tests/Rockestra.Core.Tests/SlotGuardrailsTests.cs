namespace Rockestra.Core.Tests;

public sealed class SlotGuardrailsTests
{
    [Fact]
    public void EnsureShape_throws_when_guardrails_shape_does_not_match()
    {
        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Pipeline<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 10 }
        };

        Assert.Throws<InvalidOperationException>(() =>
            guardrails.EnsureShape(SlotShape.Parallel<int, int>()));
    }

    [Fact]
    public void EnsureMaxCallsHard_throws_when_plan_exceeds_hard_cap()
    {
        var guardrails = new SlotGuardrails
        {
            Shape = SlotShape.Parallel<int, int>(),
            SafetyBudgets = new SafetyBudgets { MaxCallsHard = 1 }
        };

        Assert.Throws<InvalidOperationException>(() => guardrails.EnsureMaxCallsHard(2));
    }
}
