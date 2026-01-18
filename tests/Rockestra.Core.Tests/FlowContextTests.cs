namespace Rockestra.Core.Tests;

public sealed class FlowContextTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Constructor_preserves_injected_values()
    {
        var services = new EmptyServiceProvider();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = timeProvider.GetUtcNow().AddMilliseconds(200);

        using var cts = new CancellationTokenSource();
        var ctx = new FlowContext(
            services,
            cancellationToken: cts.Token,
            deadline,
            timeProvider);

        Assert.Same(services, ctx.Services);
        Assert.Same(timeProvider, ctx.TimeProvider);
        Assert.Equal(deadline, ctx.Deadline);
        Assert.Equal(cts.Token, ctx.CancellationToken);
    }
}
