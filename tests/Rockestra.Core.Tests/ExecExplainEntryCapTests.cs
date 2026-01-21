using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainEntryCapTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record IdentityArgs;

    private sealed class AddModule(int delta) : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + delta));
    }

    [Fact]
    public async Task Entry_caps_truncate_nodes_and_json_is_stable()
    {
        var caps = new ExecExplainEntryCaps(maxSlots: 10, maxNodesPerSlot: 2);

        var (outcome1, json1) = await ExecuteAndExplainJsonAsync(caps);
        var (outcome2, json2) = await ExecuteAndExplainJsonAsync(caps);

        Assert.Equal(OutcomeKind.Ok, outcome1.Kind);
        Assert.Equal(12, outcome1.Value);
        Assert.Equal(OutcomeKind.Ok, outcome2.Kind);
        Assert.Equal(12, outcome2.Value);

        Assert.Equal(json1, json2);

        using var doc = JsonDocument.Parse(json1);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("truncated", out var truncated));
        Assert.True(truncated.GetBoolean());

        var truncation = root.GetProperty("truncation");
        Assert.Equal("max_nodes_per_slot", truncation.GetProperty("reason").GetString());

        var slots = root.GetProperty("slots");
        Assert.Equal(2, slots.GetArrayLength());

        var parallel = slots[0];
        Assert.Equal("p", parallel.GetProperty("slot_id").GetString());
        Assert.Equal("parallel", parallel.GetProperty("kind").GetString());

        var calls = parallel.GetProperty("calls");
        Assert.Equal(2, calls.GetArrayLength());
        Assert.Equal("c1", calls[0].GetProperty("call_id").GetString());
        Assert.Equal("c2", calls[1].GetProperty("call_id").GetString());

        var pipeline = slots[1];
        Assert.Equal("pipe", pipeline.GetProperty("slot_id").GetString());
        Assert.Equal("pipeline", pipeline.GetProperty("kind").GetString());

        var steps = pipeline.GetProperty("steps");
        Assert.Equal(2, steps.GetArrayLength());
        Assert.Equal("s1", steps[0].GetProperty("step_id").GetString());
        Assert.Equal("s2", steps[1].GetProperty("step_id").GetString());
    }

    [Fact]
    public async Task Entry_caps_truncate_slots_and_json_is_stable()
    {
        var caps = new ExecExplainEntryCaps(maxSlots: 1, maxNodesPerSlot: 10);

        var (outcome1, json1) = await ExecuteAndExplainJsonAsync(caps);
        var (outcome2, json2) = await ExecuteAndExplainJsonAsync(caps);

        Assert.Equal(OutcomeKind.Ok, outcome1.Kind);
        Assert.Equal(12, outcome1.Value);
        Assert.Equal(OutcomeKind.Ok, outcome2.Kind);
        Assert.Equal(12, outcome2.Value);

        Assert.Equal(json1, json2);

        using var doc = JsonDocument.Parse(json1);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("truncated", out var truncated));
        Assert.True(truncated.GetBoolean());

        var truncation = root.GetProperty("truncation");
        Assert.Equal("max_slots", truncation.GetProperty("reason").GetString());

        var slots = root.GetProperty("slots");
        Assert.Equal(1, slots.GetArrayLength());

        var parallel = slots[0];
        Assert.Equal("p", parallel.GetProperty("slot_id").GetString());
        Assert.Equal("parallel", parallel.GetProperty("kind").GetString());

        var calls = parallel.GetProperty("calls");
        Assert.Equal(3, calls.GetArrayLength());
    }

    [Fact]
    public async Task Entry_caps_truncate_slots_and_nodes_reason_prefers_max_slots()
    {
        var caps = new ExecExplainEntryCaps(maxSlots: 1, maxNodesPerSlot: 2);

        var (outcome, json) = await ExecuteAndExplainJsonAsync(caps);

        Assert.Equal(OutcomeKind.Ok, outcome.Kind);
        Assert.Equal(12, outcome.Value);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("truncated").GetBoolean());

        var truncation = root.GetProperty("truncation");
        Assert.Equal("max_slots", truncation.GetProperty("reason").GetString());

        var slots = root.GetProperty("slots");
        Assert.Equal(1, slots.GetArrayLength());

        var calls = slots[0].GetProperty("calls");
        Assert.Equal(2, calls.GetArrayLength());
    }

    private static async Task<(Outcome<int> Outcome, string Json)> ExecuteAndExplainJsonAsync(ExecExplainEntryCaps caps)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "mod1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 1))
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "mod2",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 2))
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "mod3",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 3))
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "pipe1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 1))
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "pipe2",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 2))
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "pipe3",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 3))
            .Build();

        var metadata = new PlanMetadata(
            planId: "plan_1",
            artifactHash: "sha256:abc",
            blueprintVersion: "bp_1",
            engineVersion: "eng_1");

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "p")
                    .Call("c1", moduleTypeId: "mod1", args: new IdentityArgs(), enabled: true, policy: default)
                    .Call("c2", moduleTypeId: "mod2", args: new IdentityArgs(), enabled: true, policy: default)
                    .Call("c3", moduleTypeId: "mod3", args: new IdentityArgs(), enabled: true, policy: default)
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "pipe")
                    .Step<IdentityArgs, int>("s1", moduleTypeId: "pipe1", args: new IdentityArgs())
                    .Step<IdentityArgs, int>("s2", moduleTypeId: "pipe2", args: new IdentityArgs())
                    .Step<IdentityArgs, int>("s3", moduleTypeId: "pipe3", args: new IdentityArgs())
                    .Build())
            .Build(metadata);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("p")
                        .Parallel<int, int>()
                        .Invoke(0);

                    var sum = 0;
                    for (var i = 0; i < outcomes.Length; i++)
                    {
                        if (outcomes[i].Outcome.IsOk)
                        {
                            sum += outcomes[i].Outcome.Value;
                        }
                    }

                    return await ctx.Slot("pipe")
                        .Pipeline<int, int>()
                        .Invoke(sum);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(10),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Standard, caps);

        var outcome = await host.ExecuteAsync<int>("f1", flow).AsTask();

        Assert.True(flow.TryGetExecExplain(out var explain));
        Assert.True(explain.Truncated);

        var json = ExecExplainJson.ExportJson(explain);
        return (outcome, json);
    }
}
