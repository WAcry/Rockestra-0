using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainAttemptEventCapTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

    private sealed class AlwaysFailModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Fail("nope"));
    }

    [Fact]
    public async Task Attempt_event_budget_truncates_and_exports_reason()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AlwaysFailModule, IdentityArgs, int, int>(
                moduleTypeId: "always_fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AlwaysFailModule())
            .Build();

        var policy = new CallPolicy(
            timeoutMs: 0,
            gate: default,
            bulkhead: default,
            memo: default,
            retry: new RetryPolicy(maxAttempts: 300, on: RetryOn.Fail));

        var metadata = new PlanMetadata(
            planId: "plan_1",
            artifactHash: "sha256:abc",
            blueprintVersion: "bp_1",
            engineVersion: "eng_1");

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "always_fail", args: new IdentityArgs(), enabled: true, policy)
                    .Build())
            .Build(metadata);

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
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Standard);

        var outcome = await host.ExecuteAsync<int>("f1", flow).AsTask();
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);

        Assert.True(flow.TryGetExecExplain(out var explain));
        Assert.True(explain.Truncated);

        var json = ExecExplainJson.ExportJson(explain);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("truncated").GetBoolean());

        var truncation = root.GetProperty("truncation");
        Assert.Equal("max_attempt_events_total", truncation.GetProperty("reason").GetString());
    }
}

