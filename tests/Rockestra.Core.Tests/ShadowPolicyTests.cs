using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ShadowPolicyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record NoArgs;

    private sealed class IdentityModule : IModule<NoArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input));
        }
    }

    private sealed class ToStringModule : IModule<NoArgs, int, string>
    {
        public int Executions;

        public ValueTask<Outcome<string>> ExecuteAsync(ModuleContext<NoArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<string>>(Outcome<string>.Ok(ctx.Input.ToString()));
        }
    }

    [Fact]
    public async Task ParallelSlot_skips_shadow_when_sample_rate_is_0()
    {
        var module = new IdentityModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, NoArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call(
                        callId: "c1",
                        moduleTypeId: "id",
                        args: new NoArgs(),
                        enabled: true,
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 0, timeoutMs: 0)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(42);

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
        Assert.Equal(OutcomeKind.Skipped, outcome.Value[0].Outcome.Kind);
        Assert.Equal("shadow_not_sampled", outcome.Value[0].Outcome.Code);
        Assert.Equal(0, module.Executions);
    }

    [Fact]
    public async Task ParallelSlot_executes_shadow_when_sample_rate_is_100()
    {
        var module = new IdentityModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, NoArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call(
                        callId: "c1",
                        moduleTypeId: "id",
                        args: new NoArgs(),
                        enabled: true,
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(42);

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
        Assert.True(outcome.Value[0].Outcome.IsOk);
        Assert.Equal(42, outcome.Value[0].Outcome.Value);
        Assert.Equal(1, module.Executions);
    }

    [Fact]
    public async Task ParallelSlot_uses_shadow_budget_exceeded_when_deadline_is_exceeded()
    {
        var module = new IdentityModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<IdentityModule, NoArgs, int, int>(
                moduleTypeId: "id",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call(
                        callId: "c1",
                        moduleTypeId: "id",
                        args: new NoArgs(),
                        enabled: true,
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(42);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: timeProvider.GetUtcNow(),
            timeProvider,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal(OutcomeKind.Skipped, outcome.Value[0].Outcome.Kind);
        Assert.Equal("shadow_budget_exceeded", outcome.Value[0].Outcome.Code);
        Assert.Equal(0, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_skips_shadow_when_sample_rate_is_0()
    {
        var module = new ToStringModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ToStringModule, NoArgs, int, string>(
                moduleTypeId: "to_string",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<NoArgs, string>(
                        stepId: "s1",
                        moduleTypeId: "to_string",
                        args: new NoArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 0, timeoutMs: 0)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                static ctx => ctx.Slot("p").Pipeline<int, string>().Invoke(42))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.Equal(OutcomeKind.Skipped, outcome.Kind);
        Assert.Equal("shadow_not_sampled", outcome.Code);
        Assert.Equal(0, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_executes_shadow_when_sample_rate_is_100()
    {
        var module = new ToStringModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ToStringModule, NoArgs, int, string>(
                moduleTypeId: "to_string",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module)
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<NoArgs, string>(
                        stepId: "s1",
                        moduleTypeId: "to_string",
                        args: new NoArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                static ctx => ctx.Slot("p").Pipeline<int, string>().Invoke(42))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal("42", outcome.Value);
        Assert.Equal(1, module.Executions);
    }
}

