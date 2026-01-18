namespace Rockestra.SmokeTests;

public sealed class EndToEndSmokeTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record TestArgs(int Delta);

    private sealed class AddModule : Rockestra.Core.IModule<TestArgs, int, int>
    {
        public ValueTask<Rockestra.Core.Outcome<int>> ExecuteAsync(Rockestra.Core.ModuleContext<TestArgs, int> ctx)
            => new(Rockestra.Core.Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    [Fact]
    public async Task FlowHost_can_execute_a_flow_end_to_end()
    {
        var catalog = new Rockestra.Core.ModuleCatalogBuilder()
            .AddSingleton<AddModule, TestArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: Rockestra.Core.ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var registry = new Rockestra.Core.FlowRegistryBuilder()
            .Flow(
                flowId: "f1",
                static ctx => ctx.Call(callId: "c1", moduleTypeId: "add")
                    .With(new TestArgs(Delta: 1))
                    .Invoke(41))
            .Build();

        var host = new Rockestra.Core.FlowHost(registry, catalog);

        var flow = new Rockestra.Core.FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.True(outcome.IsOk);
        Assert.Equal(42, outcome.Value);
    }
}
