namespace Rockestra.Core.Tests;

public sealed class PlanManagerConcurrencyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record AddArgs
    {
        public int Delta { get; init; }
    }

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    [Fact]
    public async Task Concurrent_execution_while_switching_plans_is_safe()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var plan1 = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "add", args: new AddArgs { Delta = 1 }, enabled: true)
                    .Build())
            .Build();

        var plan2 = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "add", args: new AddArgs { Delta = 2 }, enabled: true)
                    .Build())
            .Build();

        var plans = new PlanManager(plan1);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return outcomes[0].Outcome;
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plans);

        const int workers = 4;
        const int workerIterations = 1500;
        const int switchIterations = 3000;

        var switcher = Task.Run(() =>
        {
            for (var i = 0; i < switchIterations; i++)
            {
                plans.Activate((i & 1) == 0 ? plan1 : plan2);
            }
        });

        var runners = new Task[workers];
        for (var w = 0; w < workers; w++)
        {
            runners[w] = Task.Run(async () =>
            {
                for (var i = 0; i < workerIterations; i++)
                {
                    var outcome = await host.ExecuteAsync<int>("f1", flow);

                    Assert.True(outcome.IsOk);
                    Assert.True(outcome.Value is 1 or 2);
                }
            });
        }

        await Task.WhenAll(runners.Concat([switcher]));
    }
}

