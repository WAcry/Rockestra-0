using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanCompilerArgsJsonNamingPolicyTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record LimitArgs
    {
        public string LimitKey { get; init; } = string.Empty;

        public int TimeoutMs { get; init; }
    }

    private sealed class EchoLimitArgsModule : IModule<LimitArgs, int, string>
    {
        public ValueTask<Outcome<string>> ExecuteAsync(ModuleContext<LimitArgs, int> ctx)
            => new(Outcome<string>.Ok(ctx.Args.LimitKey + ":" + ctx.Args.TimeoutMs));
    }

    [Fact]
    public async Task Compile_binds_snake_case_json_args_to_pascal_case_properties()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<EchoLimitArgsModule, LimitArgs, int, string>(
                moduleTypeId: "echo",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new EchoLimitArgsModule())
            .Build();

        var bundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "echo", "enabled": true, "args": { "limit_key": "k", "timeout_ms": 123 } }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var registry = new FlowRegistryBuilder()
            .Flow<string>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, string>()
                        .Invoke(0);

                    return outcomes[0].Outcome;
                })
            .Build();

        var compile = PlanCompiler.Compile(bundle, registry, catalog);
        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plan);

        var outcome = await host.ExecuteAsync<string>("f1", flow);
        Assert.True(outcome.IsOk);
        Assert.Equal("k:123", outcome.Value);
    }
}
