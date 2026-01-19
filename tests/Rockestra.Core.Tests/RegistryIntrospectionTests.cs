namespace Rockestra.Core.Tests;

public sealed class RegistryIntrospectionTests
{
    private sealed record TestArgs(int Delta);

    private sealed class NoopModule : IModule<TestArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<TestArgs, int> ctx) => new(Outcome<int>.Ok(ctx.Input));
    }

    [Fact]
    public void ModuleCatalog_contains_and_metadata_introspection_work()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<NoopModule, TestArgs, int, int>(
                moduleTypeId: "noop",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new NoopModule())
            .Build();

        Assert.True(catalog.Contains("noop"));
        Assert.False(catalog.Contains("missing"));

        Assert.True(catalog.TryGetMetadata("noop", out var metadata));
        Assert.Equal("test", metadata.Kind);
        Assert.False(catalog.TryGetMetadata("missing", out _));
    }

    [Fact]
    public void FlowRegistry_contains_enumeration_and_declared_slots_work()
    {
        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["s1", "s2"],
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(123)))
            .Build();

        Assert.True(registry.Contains("f1"));
        Assert.False(registry.Contains("missing"));
        Assert.Single(registry.FlowIds);
        Assert.Contains("f1", registry.FlowIds);

        Assert.True(registry.TryGetDeclaredSlotIds("f1", out var slotIds));
        Assert.True(slotIds.SetEquals(["s1", "s2"]));
        Assert.False(registry.TryGetDeclaredSlotIds("missing", out _));
    }
}

