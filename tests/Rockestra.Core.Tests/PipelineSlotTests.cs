namespace Rockestra.Core.Tests;

public sealed class PipelineSlotTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record ParseArgs(int Add);

    private sealed class ParseModule : IModule<ParseArgs, string, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<ParseArgs, string> ctx)
        {
            Executions++;
            return int.TryParse(ctx.Input, out var value)
                ? new ValueTask<Outcome<int>>(Outcome<int>.Ok(value + ctx.Args.Add))
                : new ValueTask<Outcome<int>>(Outcome<int>.Fail("bad_input"));
        }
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

    private sealed record FailArgs(string Code);

    private sealed class FailModule : IModule<FailArgs, int, int>
    {
        public int Executions;

        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<FailArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<int>>(Outcome<int>.Fail(ctx.Args.Code));
        }
    }

    private sealed record ToStringArgs(string Prefix);

    private sealed class ToStringModule : IModule<ToStringArgs, int, string>
    {
        public int Executions;

        public ValueTask<Outcome<string>> ExecuteAsync(ModuleContext<ToStringArgs, int> ctx)
        {
            Executions++;
            return new ValueTask<Outcome<string>>(Outcome<string>.Ok(ctx.Args.Prefix + ctx.Input));
        }
    }

    [Fact]
    public async Task PipelineSlot_supports_type_evolution_and_optional_type_preserving_steps()
    {
        var parse = new ParseModule();
        var add = new AddModule();
        var toString = new ToStringModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ParseModule, ParseArgs, string, int>(
                moduleTypeId: "parse",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: parse)
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: add)
            .AddSingleton<ToStringModule, ToStringArgs, int, string>(
                moduleTypeId: "to_string",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: toString)
            .Build();

        var slotPlans = new SlotPlanProviderBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<string>(slotId: "pipe")
                    .Step<ParseArgs, int>("parse", moduleTypeId: "parse", args: new ParseArgs(Add: 0))
                    .OptionalStep("add", moduleTypeId: "add", args: new AddArgs(Delta: 1), enabled: false)
                    .Step<ToStringArgs, string>("to_string", moduleTypeId: "to_string", args: new ToStringArgs(Prefix: "v="))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<string, string>()
                        .Invoke("41");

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

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.True(outcome.IsOk);
        Assert.Equal("v=41", outcome.Value);

        Assert.Equal(1, parse.Executions);
        Assert.Equal(0, add.Executions);
        Assert.Equal(1, toString.Executions);
    }

    [Fact]
    public async Task PipelineSlot_fails_fast_on_first_non_ok_step()
    {
        var parse = new ParseModule();
        var fail = new FailModule();
        var toString = new ToStringModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ParseModule, ParseArgs, string, int>(
                moduleTypeId: "parse",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: parse)
            .AddSingleton<FailModule, FailArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: fail)
            .AddSingleton<ToStringModule, ToStringArgs, int, string>(
                moduleTypeId: "to_string",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: toString)
            .Build();

        var slotPlans = new SlotPlanProviderBuilder()
            .Add(
                flowId: "f1",
                slotPlan: PipelineSlotPlan
                    .Create<string>(slotId: "pipe")
                    .Step<ParseArgs, int>("parse", moduleTypeId: "parse", args: new ParseArgs(Add: 0))
                    .Step("fail", moduleTypeId: "fail", args: new FailArgs(Code: "nope"))
                    .Step<ToStringArgs, string>("to_string", moduleTypeId: "to_string", args: new ToStringArgs(Prefix: "v="))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                async ctx =>
                {
                    var outcome = await ctx.Slot("pipe")
                        .Pipeline<string, string>()
                        .Invoke("41");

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

        var outcome = await host.ExecuteAsync<string>("f1", flow);

        Assert.Equal(OutcomeKind.Fail, outcome.Kind);
        Assert.Equal("nope", outcome.Code);

        Assert.Equal(1, parse.Executions);
        Assert.Equal(1, fail.Executions);
        Assert.Equal(0, toString.Executions);
    }
}
