namespace Rockestra.Core.Tests;

public sealed class FlowRegistryTests
{
    [Fact]
    public async Task Can_register_and_resolve_flow()
    {
        var registry = new FlowRegistryBuilder()
            .Flow(
                flowId: "f1",
                static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(123)))
            .Build();

        var flow = registry.Get<int>("f1");

        var outcome = await flow(default);
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
    }
}
