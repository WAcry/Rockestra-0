using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ShadowPolicyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class AttributesServiceProvider(IFlowAttributes attrs) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IFlowAttributes) ? attrs : null;
    }

    private sealed class TestFlowAttributes(Dictionary<string, string> values) : IFlowAttributes
    {
        public bool TryGet(string key, out string value)
        {
            if (values.TryGetValue(key, out var v))
            {
                value = v;
                return true;
            }

            value = string.Empty;
            return false;
        }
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
                            shadow: new ShadowPolicy(sampleRate: 0, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd)))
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
        Assert.Equal(OutcomeCodes.ShadowNotSampled, outcome.Value[0].Outcome.Code);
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
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd)))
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
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd)))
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
        Assert.Equal(OutcomeCodes.ShadowBudgetExceeded, outcome.Value[0].Outcome.Code);
        Assert.Equal(0, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_skips_shadow_when_sample_rate_is_0()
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
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<NoArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "id",
                        args: new NoArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 0, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p").Pipeline<int>().Invoke(42))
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
        Assert.Equal(42, outcome.Value);
        Assert.Equal(0, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_executes_shadow_when_sample_rate_is_100()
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
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<NoArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "id",
                        args: new NoArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate: 100, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                static ctx => ctx.Slot("p").Pipeline<int>().Invoke(42))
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
        Assert.Equal(42, outcome.Value);
        Assert.Equal(1, module.Executions);
    }

    [Fact]
    public async Task ParallelSlot_shadow_sampling_is_deterministic_with_hash_attr_and_salt()
    {
        const string hashAttr = "user_id";
        const string salt = "shadow_exp_a";
        const int sampleRate = 50;

        var subject = FindSubject(bucket => bucket < sampleRate, salt);
        var expectedSampled = ComputeBucket100(salt, subject) < sampleRate;
        Assert.True(expectedSampled);

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [hashAttr] = subject,
        });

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
                            shadow: new ShadowPolicy(sampleRate, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd, hashAttr, salt)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<OutcomeKind>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(42);

                    return Outcome<OutcomeKind>.Ok(outcomes[0].Outcome.Kind);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        for (var i = 0; i < 25; i++)
        {
            var outcome = await host.ExecuteAsync<OutcomeKind>("f1", flow);
            Assert.True(outcome.IsOk);
            Assert.Equal(OutcomeKind.Ok, outcome.Value);
        }

        Assert.Equal(25, module.Executions);
    }

    [Fact]
    public async Task PipelineSlot_shadow_sampling_is_deterministic_with_hash_attr_and_salt()
    {
        const string hashAttr = "user_id";
        const string salt = "shadow_exp_a";
        const int sampleRate = 50;

        var subject = FindSubject(bucket => bucket < sampleRate, salt);
        var expectedSampled = ComputeBucket100(salt, subject) < sampleRate;
        Assert.True(expectedSampled);

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [hashAttr] = subject,
        });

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
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "p")
                    .Step<NoArgs, int>(
                        stepId: "s1",
                        moduleTypeId: "id",
                        args: new NoArgs(),
                        policy: new CallPolicy(
                            timeoutMs: 0,
                            gate: default,
                            bulkhead: default,
                            memo: default,
                            retry: default,
                            hedge: default,
                            shadow: new ShadowPolicy(sampleRate, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd, hashAttr, salt)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["p"],
                blueprint: static ctx => ctx.Slot("p").Pipeline<int>().Invoke(42))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        for (var i = 0; i < 25; i++)
        {
            var outcome = await host.ExecuteAsync<int>("f1", flow);
            Assert.True(outcome.IsOk);
            Assert.Equal(42, outcome.Value);
        }

        Assert.Equal(25, module.Executions);
    }

    [Fact]
    public async Task ParallelSlot_does_not_sample_when_hash_attr_value_is_missing()
    {
        const string hashAttr = "user_id";
        const string salt = "shadow_exp_a";
        const int sampleRate = 50;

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
                            shadow: new ShadowPolicy(sampleRate, timeoutMs: 0, capMs: 10, join: ShadowJoinMode.StepEnd, hashAttr, salt)))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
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

        for (var i = 0; i < 25; i++)
        {
            var outcome = await host.ExecuteAsync<CallOutcome<int>[]>("f1", flow);
            Assert.True(outcome.IsOk);
            Assert.Equal(OutcomeKind.Skipped, outcome.Value[0].Outcome.Kind);
            Assert.Equal(OutcomeCodes.ShadowNotSampled, outcome.Value[0].Outcome.Code);
        }

        Assert.Equal(0, module.Executions);
    }

    private static string FindSubject(Func<int, bool> predicate, string salt)
    {
        for (var i = 0; i < 10_000; i++)
        {
            var subject = $"user-{i}";
            var bucket = ComputeBucket100(salt, subject);
            if (predicate(bucket))
            {
                return subject;
            }
        }

        throw new InvalidOperationException("Failed to find a subject that matches the predicate.");
    }

    private static int ComputeBucket100(string salt, string subject)
        => (int)(ComputeFnv1a64(salt, subject) % 100);

    private static ulong ComputeFnv1a64(string salt, string subject)
    {
        const ulong offset = 14695981039346656037;

        var hash = offset;
        hash = Add(hash, salt);
        hash = Add(hash, "|");
        hash = Add(hash, subject);
        return hash;
    }

    private static ulong Add(ulong hash, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            hash ^= (byte)c;
            hash *= 1099511628211;
            hash ^= (byte)(c >> 8);
            hash *= 1099511628211;
        }

        return hash;
    }
}
