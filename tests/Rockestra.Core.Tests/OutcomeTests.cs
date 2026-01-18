namespace Rockestra.Core.Tests;

public sealed class OutcomeTests
{
    [Fact]
    public void Default_is_Unset()
    {
        Outcome<int> outcome = default;

        Assert.Equal(OutcomeKind.Unset, outcome.Kind);
        Assert.False(outcome.IsOk);
        Assert.True(outcome.IsUnset);
    }

    [Fact]
    public void Default_Value_throws()
    {
        Outcome<int> outcome = default;
        Assert.Throws<InvalidOperationException>(() => outcome.Value);
    }

    [Fact]
    public void Default_Code_throws()
    {
        Outcome<int> outcome = default;
        Assert.Throws<InvalidOperationException>(() => outcome.Code);
    }

    [Fact]
    public void Ok_has_value()
    {
        var outcome = Outcome<int>.Ok(42);
        Assert.True(outcome.IsOk);
        Assert.Equal(42, outcome.Value);
    }
}
