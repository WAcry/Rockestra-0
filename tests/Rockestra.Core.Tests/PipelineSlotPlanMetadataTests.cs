namespace Rockestra.Core.Tests;

public sealed class PipelineSlotPlanMetadataTests
{
    private sealed record ParseArgs(int Add);

    [Fact]
    public void PipelineSlotPlan_exposes_step_metadata_in_execution_order()
    {
        var parsePolicy = default(CallPolicy).WithTimeoutMs(11);
        var addPolicy = default(CallPolicy).WithTimeoutMs(22);
        var toStringPolicy = default(CallPolicy).WithTimeoutMs(33);

        var plan = PipelineSlotPlan
            .Create<string>(slotId: "pipe")
            .Step<ParseArgs, int>("parse", moduleTypeId: "parse", args: new ParseArgs(Add: 0), policy: parsePolicy)
            .OptionalStep("add", moduleTypeId: "add", args: new ParseArgs(Add: 1), enabled: false, policy: addPolicy)
            .Step<ParseArgs, string>("to_string", moduleTypeId: "to_string", args: new ParseArgs(Add: 2), policy: toStringPolicy)
            .Build();

        var steps = plan.Steps;

        Assert.Equal(plan.StepCount, steps.Length);
        Assert.Equal(3, steps.Length);

        Assert.Equal("parse", steps[0].StepId);
        Assert.Equal("parse", steps[0].ModuleTypeId);
        Assert.False(steps[0].IsOptional);
        Assert.True(steps[0].DefaultEnabled);
        Assert.Equal(11, steps[0].Policy.TimeoutMs);

        Assert.Equal("add", steps[1].StepId);
        Assert.Equal("add", steps[1].ModuleTypeId);
        Assert.True(steps[1].IsOptional);
        Assert.False(steps[1].DefaultEnabled);
        Assert.Equal(22, steps[1].Policy.TimeoutMs);

        Assert.Equal("to_string", steps[2].StepId);
        Assert.Equal("to_string", steps[2].ModuleTypeId);
        Assert.False(steps[2].IsOptional);
        Assert.True(steps[2].DefaultEnabled);
        Assert.Equal(33, steps[2].Policy.TimeoutMs);
    }
}

