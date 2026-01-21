namespace Rockestra.Core.Tests;

public sealed class FlowContextTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class TestSink : IRockestraSink
    {
        public void Write<TEvent>(in TEvent evt)
        {
        }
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

    [Fact]
    public void Sink_defaults_to_null()
    {
        var services = new EmptyServiceProvider();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = timeProvider.GetUtcNow().AddMilliseconds(200);

        var ctx = new FlowContext(
            services,
            cancellationToken: CancellationToken.None,
            deadline,
            timeProvider);

        Assert.Null(ctx.Sink);
    }

    [Fact]
    public void Sink_is_observable_on_flow_context()
    {
        var services = new EmptyServiceProvider();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = timeProvider.GetUtcNow().AddMilliseconds(200);
        var sink = new TestSink();

        var ctx = new FlowContext(
            services,
            cancellationToken: CancellationToken.None,
            deadline,
            timeProvider)
        {
            Sink = sink,
        };

        Assert.Same(sink, ctx.Sink);
    }

    [Fact]
    public void Sink_is_observable_on_module_context_created_from_flow_context()
    {
        var services = new EmptyServiceProvider();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = timeProvider.GetUtcNow().AddMilliseconds(200);
        var sink = new TestSink();

        var flow = new FlowContext(
            services,
            cancellationToken: CancellationToken.None,
            deadline,
            timeProvider)
        {
            Sink = sink,
        };

        var module = new ModuleContext<object, int>(
            callId: "call",
            moduleTypeId: "module",
            args: new object(),
            input: 123,
            flow);

        Assert.Same(sink, module.Sink);
    }

    [Fact]
    public void TryGetExecExplain_returns_false_by_default()
    {
        var services = new EmptyServiceProvider();
        var timeProvider = new TestTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = timeProvider.GetUtcNow().AddMilliseconds(200);

        var ctx = new FlowContext(
            services,
            cancellationToken: CancellationToken.None,
            deadline,
            timeProvider);

        Assert.False(ctx.TryGetExecExplain(out _));
    }
}
