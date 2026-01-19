using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class RetryPolicyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

    private sealed class FlakyFailThenOkModule : IModule<IdentityArgs, int, int>
    {
        private readonly int _failCount;

        public FlakyFailThenOkModule(int failCount)
        {
            if (failCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(failCount), failCount, "FailCount must be non-negative.");
            }

            _failCount = failCount;
        }

        public int Executions { get; private set; }

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            Executions++;

            if (Executions <= _failCount)
            {
                return new ValueTask<Outcome<int>>(Outcome<int>.Fail("nope"));
            }

            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(ctx.Input));
        }
    }

    private sealed class FailAndAdvanceTimeModule : IModule<IdentityArgs, int, int>
    {
        private readonly ManualTimeProvider _time;
        private readonly TimeSpan _advanceBy;

        public FailAndAdvanceTimeModule(ManualTimeProvider time, TimeSpan advanceBy)
        {
            _time = time;
            _advanceBy = advanceBy;
        }

        public int Executions { get; private set; }

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            Executions++;
            _time.Advance(_advanceBy);
            return new ValueTask<Outcome<int>>(Outcome<int>.Fail("nope"));
        }
    }

    [Fact]
    public async Task ParallelSlot_retries_only_on_configured_outcome_kinds_and_stops_on_first_ok()
    {
        var flaky = new FlakyFailThenOkModule(failCount: 1);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FlakyFailThenOkModule, IdentityArgs, int, int>(
                moduleTypeId: "flaky",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: flaky)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: new RetryPolicy(maxAttempts: 2, on: RetryOn.Fail));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "flaky", args: new IdentityArgs(), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(123);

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
        Assert.Single(outcome.Value);
        Assert.True(outcome.Value[0].Outcome.IsOk);
        Assert.Equal(123, outcome.Value[0].Outcome.Value);
        Assert.Equal(2, flaky.Executions);
    }

    [Fact]
    public async Task PipelineSlot_retries_steps_until_ok_when_configured()
    {
        var flaky = new FlakyFailThenOkModule(failCount: 2);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FlakyFailThenOkModule, IdentityArgs, int, int>(
                moduleTypeId: "flaky",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: flaky)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: new RetryPolicy(maxAttempts: 3, on: RetryOn.Fail));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe")
                    .Step<IdentityArgs, int>("s1", moduleTypeId: "flaky", args: new IdentityArgs(), policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(7);

                    return outcome;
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
        Assert.Equal(7, outcome.Value);
        Assert.Equal(3, flaky.Executions);
    }

    [Fact]
    public async Task ParallelSlot_does_not_start_retry_when_deadline_budget_is_exhausted()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = time.GetUtcNow().AddMilliseconds(1);

        var module = new FailAndAdvanceTimeModule(time, advanceBy: TimeSpan.FromMinutes(1));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FailAndAdvanceTimeModule, IdentityArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: new RetryPolicy(maxAttempts: 3, on: RetryOn.Fail));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "fail", args: new IdentityArgs(), enabled: true, policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline,
            timeProvider: time,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Single(outcome.Value);
        Assert.Equal(OutcomeKind.Fail, outcome.Value[0].Outcome.Kind);
        Assert.Equal(1, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_does_not_start_retry_when_deadline_budget_is_exhausted()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deadline = time.GetUtcNow().AddMilliseconds(1);

        var module = new FailAndAdvanceTimeModule(time, advanceBy: TimeSpan.FromMinutes(1));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<FailAndAdvanceTimeModule, IdentityArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: module)
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: new RetryPolicy(maxAttempts: 3, on: RetryOn.Fail));

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe")
                    .Step<IdentityArgs, int>("s1", moduleTypeId: "fail", args: new IdentityArgs(), policy: policy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(0);

                    return outcome;
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline,
            timeProvider: time,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>("f1", flow);

        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal(1, module.Executions);
    }
}
