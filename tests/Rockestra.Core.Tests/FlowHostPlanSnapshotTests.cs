namespace Rockestra.Core.Tests;

public sealed class FlowHostPlanSnapshotTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record StampArgs(string Value);

    private sealed record SlotResult(string Value, PlanMetadata Metadata);

    private sealed record FlowResult(SlotResult Slot1, SlotResult Slot2);

    private sealed class StampModule : IModule<StampArgs, int, SlotResult>
    {
        public ValueTask<Outcome<SlotResult>> ExecuteAsync(ModuleContext<StampArgs, int> ctx)
            => new(Outcome<SlotResult>.Ok(new SlotResult(ctx.Args.Value, ctx.Flow.PlanMetadata)));
    }

    [Fact]
    public async Task ExecuteAsync_captures_single_plan_snapshot_and_plan_metadata_for_request()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<StampModule, StampArgs, int, SlotResult>(
                moduleTypeId: "stamp",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new StampModule())
            .Build();

        var plan1Metadata = new PlanMetadata(
            planId: "plan-1",
            artifactHash: "artifact_hash_1",
            blueprintVersion: "blueprint_version_1",
            engineVersion: "engine_version_1");

        var plan2Metadata = new PlanMetadata(
            planId: "plan-2",
            artifactHash: "artifact_hash_2",
            blueprintVersion: "blueprint_version_2",
            engineVersion: "engine_version_2");

        var plan1 = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "s1")
                    .Step<StampArgs, SlotResult>("stamp", moduleTypeId: "stamp", args: new StampArgs("A1"))
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "s2")
                    .Step<StampArgs, SlotResult>("stamp", moduleTypeId: "stamp", args: new StampArgs("A2"))
                    .Build())
            .Build(plan1Metadata);

        var plan2 = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "s1")
                    .Step<StampArgs, SlotResult>("stamp", moduleTypeId: "stamp", args: new StampArgs("B1"))
                    .Build())
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<int>(slotId: "s2")
                    .Step<StampArgs, SlotResult>("stamp", moduleTypeId: "stamp", args: new StampArgs("B2"))
                    .Build())
            .Build(plan2Metadata);

        var plans = new PlanManager(plan1);

        var registry = new FlowRegistryBuilder()
            .Flow<FlowResult>(
                flowId: "f1",
                async ctx =>
                {
                    var slot1 = await ctx.Slot("s1")
                        .Pipeline<int, SlotResult>()
                        .Invoke(0);

                    if (!slot1.IsOk)
                    {
                        return Outcome<FlowResult>.Fail(slot1.Code);
                    }

                    plans.Activate(plan2);

                    var slot2 = await ctx.Slot("s2")
                        .Pipeline<int, SlotResult>()
                        .Invoke(0);

                    if (!slot2.IsOk)
                    {
                        return Outcome<FlowResult>.Fail(slot2.Code);
                    }

                    return Outcome<FlowResult>.Ok(new FlowResult(slot1.Value, slot2.Value));
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plans);

        var outcome = await host.ExecuteAsync<FlowResult>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal("A1", outcome.Value.Slot1.Value);
        Assert.Equal("A2", outcome.Value.Slot2.Value);

        Assert.Equal(plan1Metadata.PlanId, outcome.Value.Slot1.Metadata.PlanId);
        Assert.Equal(plan1Metadata.ArtifactHash, outcome.Value.Slot1.Metadata.ArtifactHash);
        Assert.Equal(plan1Metadata.BlueprintVersion, outcome.Value.Slot1.Metadata.BlueprintVersion);
        Assert.Equal(plan1Metadata.EngineVersion, outcome.Value.Slot1.Metadata.EngineVersion);

        Assert.Equal(plan1Metadata.PlanId, outcome.Value.Slot2.Metadata.PlanId);
        Assert.Equal(plan1Metadata.ArtifactHash, outcome.Value.Slot2.Metadata.ArtifactHash);
        Assert.Equal(plan1Metadata.BlueprintVersion, outcome.Value.Slot2.Metadata.BlueprintVersion);
        Assert.Equal(plan1Metadata.EngineVersion, outcome.Value.Slot2.Metadata.EngineVersion);
    }
}

