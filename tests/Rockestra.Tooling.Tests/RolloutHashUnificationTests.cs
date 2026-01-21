using System.Globalization;
using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class RolloutHashUnificationTests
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
    public void Tooling_does_not_define_a_rollout_hash_implementation()
    {
        var toolingAssembly = typeof(PlanCompiler).Assembly;
        var type = toolingAssembly.GetType("Rockestra.Tooling.OverlaySelectorEvaluator+RolloutHash", throwOnError: false);

        Assert.Null(type);
    }

    [Theory]
    [InlineData("s1", "user:alice")]
    [InlineData("s1", "user:bob")]
    [InlineData("s2", "user:carol")]
    [InlineData("salt", "user:david")]
    public async Task Overlay_selector_rollout_bucket_matches_core(string salt, string subject)
    {
        var bucket = global::Rockestra.Core.RolloutHash.ComputeBucket100(salt, subject);

        if (bucket == 99)
        {
            await AssertOverlayNotAppliedAsync(percent: 99, salt, subject);
            return;
        }

        if (bucket == 0)
        {
            await AssertOverlayAppliedAsync(percent: 1, salt, subject);
            return;
        }

        await AssertOverlayNotAppliedAsync(percent: bucket, salt, subject);
        await AssertOverlayAppliedAsync(percent: bucket + 1, salt, subject);
    }

    private static async Task AssertOverlayAppliedAsync(int percent, string salt, string subject)
    {
        var outcome = await ExecuteAsync(percent, salt, subject);
        Assert.True(outcome.IsOk);
        Assert.Equal(2, outcome.Value);
    }

    private static async Task AssertOverlayNotAppliedAsync(int percent, string salt, string subject)
    {
        var outcome = await ExecuteAsync(percent, salt, subject);
        Assert.True(outcome.IsOk);
        Assert.Equal(1, outcome.Value);
    }

    private static async Task<Outcome<int>> ExecuteAsync(int percent, string salt, string subject)
    {
        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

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

        var bundle = ParseBundle(percent, salt);

        var compile = PlanCompiler.Compile(
            bundle,
            registry,
            catalog,
            blueprintVersion: "bp",
            selectorInput: new OverlaySelectorInput(
                Env: null,
                Variants: null,
                Attrs: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["user_id"] = subject,
                }));

        Assert.False(compile.HasErrors);
        var plan = compile.Plan ?? throw new InvalidOperationException("Expected plan.");

        var host = new FlowHost(registry, catalog);

        return await host.ExecuteAsync<int>(
            "f1",
            new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                timeProvider: TimeProvider.System,
                slotPlans: plan));
    }

    private static ArtifactBundle ParseBundle(int percent, string salt)
    {
        var json = """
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
          },
          "overlays": [
            {
              "layer": "experiment",
              "overlay_id": "o1",
              "selector": {
                "rollout": { "percent": __PERCENT__, "hash_attr": "user_id", "salt": "__SALT__" }
              },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "args": { "delta": 2 } }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """;

        json = json.Replace("__PERCENT__", percent.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        json = json.Replace("__SALT__", salt, StringComparison.Ordinal);

        return ArtifactBundleJson.Parse(json);
    }
}
