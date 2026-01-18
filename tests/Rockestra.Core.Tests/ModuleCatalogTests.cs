namespace Rockestra.Core.Tests;

public sealed class ModuleCatalogTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record TestArgs(int Delta);

    private sealed class AddModule : IModule<TestArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<TestArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    [Fact]
    public async Task Singleton_registration_can_be_executed()
    {
        var builder = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, TestArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule());

        var catalog = builder.Build();

        var entry = catalog.Get<TestArgs, int, int>("add");

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var ctx = new ModuleContext<TestArgs, int>(
            callId: "c1",
            moduleTypeId: "add",
            args: new TestArgs(Delta: 1),
            input: 41,
            flow);

        var outcome = await entry.ExecuteAsync(ctx);

        Assert.True(outcome.IsOk);
        Assert.Equal(42, outcome.Value);
        Assert.Equal(ModuleLifetime.Singleton, entry.Metadata.Lifetime);
    }

    [Fact]
    public void Register_requires_explicit_semantics()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ModuleCatalogBuilder().AddSingleton<AddModule, TestArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: default,
                module: new AddModule()));
    }
}
