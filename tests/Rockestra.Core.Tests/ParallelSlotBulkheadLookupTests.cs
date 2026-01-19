using System.Reflection;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ParallelSlotBulkheadLookupTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record AddArgs(int Delta);

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    [Fact]
    public async Task ParallelSlot_slot_bulkhead_GetOrAdd_is_called_once_per_slot_invocation()
    {
        const int callCount = 32;

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var planBuilder = ParallelSlotPlan.Create<int, int>(slotId: "cg", maxConcurrency: callCount);
        for (var i = 0; i < callCount; i++)
        {
            planBuilder = planBuilder.Call($"c{i}", moduleTypeId: "add", args: new AddArgs(Delta: i), enabled: true);
        }

        var slotPlans = new PlanInstanceBuilder()
            .Add(flowId: "f1", slotPlan: planBuilder.Build())
            .Build();

        var bulkheadGetOrAddCalls = -1;

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    bulkheadGetOrAddCalls = BulkheadIntrospection.GetBulkheadGetOrAddCallCount(ctx);
                    return Outcome<int>.Ok(outcomes.Length);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(callCount, outcome.Value);
        Assert.Equal(1, bulkheadGetOrAddCalls);
    }

    [Fact]
    public async Task ParallelSlot_limit_key_bulkhead_GetOrAdd_is_deduped_per_unique_limit_key_per_slot_invocation()
    {
        const int callCount = 32;

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var policy = new CallPolicy(timeoutMs: 0, gate: default, bulkhead: new BulkheadPolicy(limitKey: "shared"), memo: default);

        var planBuilder = ParallelSlotPlan.Create<int, int>(slotId: "cg", maxConcurrency: callCount);
        for (var i = 0; i < callCount; i++)
        {
            planBuilder = planBuilder.Call($"c{i}", moduleTypeId: "add", args: new AddArgs(Delta: i), enabled: true, policy: policy);
        }

        var slotPlans = new PlanInstanceBuilder()
            .Add(flowId: "f1", slotPlan: planBuilder.Build())
            .Build();

        var bulkheadGetOrAddCalls = -1;

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    bulkheadGetOrAddCalls = BulkheadIntrospection.GetBulkheadGetOrAddCallCount(ctx);
                    return Outcome<int>.Ok(outcomes.Length);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(callCount, outcome.Value);

        // One lookup for the slot bulkhead and one for the shared limit key bulkhead.
        Assert.Equal(2, bulkheadGetOrAddCalls);
    }

    private static class BulkheadIntrospection
    {
        private static readonly FieldInfo ExecField = typeof(BlueprintContext)
            .GetField("_exec", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BlueprintContext._exec field not found.");

        public static int GetBulkheadGetOrAddCallCount(BlueprintContext ctx)
        {
            var exec = ExecField.GetValue(ctx) ?? throw new InvalidOperationException("BlueprintContext._exec is null.");

            var bulkheadsProperty = exec.GetType()
                .GetProperty("Bulkheads", BindingFlags.Instance | BindingFlags.Public)
                ?? throw new InvalidOperationException("FlowExecution.Bulkheads property not found.");

            var bulkheads = bulkheadsProperty.GetValue(exec) ?? throw new InvalidOperationException("FlowExecution.Bulkheads returned null.");

            var callCountProperty = bulkheads.GetType()
                .GetProperty("GetOrAddCallCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("BulkheadStore.GetOrAddCallCount property not found.");

            var value = callCountProperty.GetValue(bulkheads) ?? throw new InvalidOperationException("BulkheadStore.GetOrAddCallCount returned null.");
            return (int)value;
        }
    }
}

