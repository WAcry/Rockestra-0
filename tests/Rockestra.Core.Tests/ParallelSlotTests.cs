namespace Rockestra.Core.Tests;

public sealed class ParallelSlotTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record AddArgs(int Delta);

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
        }
    }

    [Fact]
    public async Task ParallelSlot_returns_fixed_length_results_and_includes_skipped_for_disabled_calls()
    {
        var add1 = new AddModule();
        var add2 = new AddModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add_1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add1)
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add_2",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add2)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "add_1", args: new AddArgs(Delta: 1), enabled: true)
                    .Call("c2", moduleTypeId: "add_2", args: new AddArgs(Delta: 100), enabled: false)
                    .Call("c3", moduleTypeId: "add_2", args: new AddArgs(Delta: 2), enabled: true)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(10);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);

        var results = outcome.Value;
        Assert.Equal(3, results.Length);

        Assert.Equal("c1", results[0].CallId);
        Assert.Equal("add_1", results[0].ModuleTypeId);
        Assert.True(results[0].Outcome.IsOk);
        Assert.Equal(11, results[0].Outcome.Value);

        Assert.Equal("c2", results[1].CallId);
        Assert.Equal("add_2", results[1].ModuleTypeId);
        Assert.Equal(OutcomeKind.Skipped, results[1].Outcome.Kind);
        Assert.Equal(OutcomeCodes.Disabled, results[1].Outcome.Code);

        Assert.Equal("c3", results[2].CallId);
        Assert.Equal("add_2", results[2].ModuleTypeId);
        Assert.True(results[2].Outcome.IsOk);
        Assert.Equal(12, results[2].Outcome.Value);

        Assert.Equal(1, add1.Executions);
        Assert.Equal(1, add2.Executions);
    }
}
