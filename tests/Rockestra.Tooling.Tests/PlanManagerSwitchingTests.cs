using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class PlanManagerSwitchingTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed record AddArgs
    {
        public int Delta { get; init; }
    }

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    [Fact]
    public async Task Switching_plans_is_LKG_safe_and_changes_runtime_behavior()
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var bundle1 = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 1 } }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var bundle2 = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a2",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": 2 } }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                declaredSlotIds: ["cg"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return outcomes[0].Outcome;
                })
            .Build();

        var compile1 = PlanCompiler.Compile(bundle1, registry, catalog);
        Assert.False(compile1.HasErrors);

        var compile2 = PlanCompiler.Compile(bundle2, registry, catalog);
        Assert.False(compile2.HasErrors);

        var plans = new PlanManager(compile1.Plan);

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans: plans);

        var v1 = await host.ExecuteAsync<int>("f1", flow);
        Assert.True(v1.IsOk);
        Assert.Equal(1, v1.Value);

        plans.Activate(compile2.Plan!);

        var v2 = await host.ExecuteAsync<int>("f1", flow);
        Assert.True(v2.IsOk);
        Assert.Equal(2, v2.Value);

        var badBundle = ArtifactBundleJson.Parse("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a3",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true, "args": { "delta": "nope" } }
                    ]
                  }
                }
              }
            }
          }
        }
        """);

        var badCompile = PlanCompiler.Compile(badBundle, registry, catalog);
        Assert.True(badCompile.HasErrors);
        Assert.False(plans.TryActivate(badCompile.Plan));

        var v3 = await host.ExecuteAsync<int>("f1", flow);
        Assert.True(v3.IsOk);
        Assert.Equal(2, v3.Value);
    }
}
