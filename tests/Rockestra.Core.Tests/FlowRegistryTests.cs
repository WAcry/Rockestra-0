namespace Rockestra.Core.Tests;

public sealed class FlowRegistryTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    [Fact]
    public async Task Can_register_and_resolve_flow()
    {
        var registry = new FlowRegistryBuilder()
            .Add(
                flowId: "f1",
                static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(123)))
            .Build();

        var flow = registry.Get<int>("f1");

        var ctx = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await flow(ctx);
        Assert.True(outcome.IsOk);
        Assert.Equal(123, outcome.Value);
    }
}
