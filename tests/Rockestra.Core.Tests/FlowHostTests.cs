namespace Rockestra.Core.Tests;

public sealed class FlowHostTests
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

    private sealed class ThrowSyncModule : IModule<TestArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<TestArgs, int> ctx)
            => throw new InvalidOperationException("Boom.");
    }

    private sealed class ThrowAsyncModule : IModule<TestArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<TestArgs, int> ctx)
            => new(Task.FromException<Outcome<int>>(new InvalidOperationException("Boom.")));
    }

    [Fact]
    public async Task Can_execute_flow_by_id_with_ctx_call()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, TestArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow(
                flowId: "f1",
                static ctx => ctx.Call(callId: "c1", moduleTypeId: "add")
                    .With(new TestArgs(Delta: 1))
                    .Invoke(41))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.True(outcome.IsOk);
        Assert.Equal(42, outcome.Value);
    }

    [Fact]
    public async Task Unhandled_exception_in_module_is_mapped_to_fail_outcome()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ThrowSyncModule, TestArgs, int, int>(
                moduleTypeId: "boom",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ThrowSyncModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow(
                flowId: "f1",
                static ctx => ctx.Call(callId: "c1", moduleTypeId: "boom")
                    .With(new TestArgs(Delta: 1))
                    .Invoke(41))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("E_UNHANDLED_EXCEPTION", outcome.Code);
    }

    [Fact]
    public async Task Unhandled_exception_in_async_module_is_mapped_to_fail_outcome()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ThrowAsyncModule, TestArgs, int, int>(
                moduleTypeId: "boom",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ThrowAsyncModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow(
                flowId: "f1",
                static ctx => ctx.Call(callId: "c1", moduleTypeId: "boom")
                    .With(new TestArgs(Delta: 1))
                    .Invoke(41))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("E_UNHANDLED_EXCEPTION", outcome.Code);
    }

    [Fact]
    public async Task Unhandled_exception_in_flow_is_mapped_to_fail_outcome()
    {
        var catalog = new ModuleCatalogBuilder().Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static _ => throw new InvalidOperationException("Boom."))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("E_UNHANDLED_EXCEPTION", outcome.Code);
    }

    [Fact]
    public async Task OperationCanceledException_in_flow_is_mapped_to_fail_when_flow_token_is_not_canceled()
    {
        var catalog = new ModuleCatalogBuilder().Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static _ => throw new OperationCanceledException())
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("E_UNEXPECTED_CANCELLATION", outcome.Code);
    }

    [Fact]
    public async Task OperationCanceledException_in_flow_is_mapped_to_canceled_when_flow_token_is_canceled()
    {
        var catalog = new ModuleCatalogBuilder().Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static _ => throw new OperationCanceledException())
            .Build();

        var host = new FlowHost(registry, catalog);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: cts.Token,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Canceled, outcome.Kind);
    }

    [Fact]
    public async Task OperationCanceledException_in_async_flow_is_mapped_to_fail_when_flow_token_is_not_canceled()
    {
        var catalog = new ModuleCatalogBuilder().Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static _ => new ValueTask<Outcome<int>>(Task.FromCanceled<Outcome<int>>(new CancellationToken(canceled: true))))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("E_UNEXPECTED_CANCELLATION", outcome.Code);
    }
}

