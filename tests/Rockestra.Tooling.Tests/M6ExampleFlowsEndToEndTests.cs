using System.Text;
using Rockestra.Core;

namespace Rockestra.Tooling.Tests;

public sealed class M6ExampleFlowsEndToEndTests
{
    private sealed class AttributesServiceProvider(IFlowAttributes attrs) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IFlowAttributes) ? attrs : null;
    }

    private sealed class TestFlowAttributes(Dictionary<string, string> values) : IFlowAttributes
    {
        public bool TryGet(string key, out string value) => values.TryGetValue(key, out value);
    }

    private sealed class DictGuardrailsProvider(Dictionary<string, Dictionary<string, SlotGuardrails>> map) : ISlotGuardrailsProvider
    {
        public SlotGuardrails? Get(string flowId, string slotId)
            => map.TryGetValue(flowId, out var bySlot) && bySlot.TryGetValue(slotId, out var guardrails) ? guardrails : null;
    }

    private static string ReadRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rockestra.slnx")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            throw new InvalidOperationException("Unable to locate repo root (Rockestra.slnx).");
        }

        return File.ReadAllText(Path.Combine(dir.FullName, relativePath), Encoding.UTF8);
    }

    private sealed record HomefeedRequest(int UserId);

    private sealed record GenerateCandidatesArgs
    {
        public int DelayMs { get; init; }
        public int Base { get; init; }
        public int Count { get; init; }
    }

    private sealed class GenerateCandidatesModule : IModule<GenerateCandidatesArgs, HomefeedRequest, int[]>
    {
        public async ValueTask<Outcome<int[]>> ExecuteAsync(ModuleContext<GenerateCandidatesArgs, HomefeedRequest> ctx)
        {
            if (ctx.Args.DelayMs > 0)
            {
                await Task.Delay(ctx.Args.DelayMs, ctx.CancellationToken);
            }

            var count = ctx.Args.Count <= 0 ? 0 : ctx.Args.Count;
            var arr = new int[count];
            var start = ctx.Args.Base;
            for (var i = 0; i < arr.Length; i++)
            {
                arr[i] = start + i;
            }

            return Outcome<int[]>.Ok(arr);
        }
    }

    private sealed record FilterEvenArgs;

    private sealed class FilterEvenModule : IModule<FilterEvenArgs, int[], int[]>
    {
        public ValueTask<Outcome<int[]>> ExecuteAsync(ModuleContext<FilterEvenArgs, int[]> ctx)
        {
            var input = ctx.Input;
            var count = 0;
            for (var i = 0; i < input.Length; i++)
            {
                if ((input[i] & 1) == 0)
                {
                    count++;
                }
            }

            var output = new int[count];
            var w = 0;
            for (var i = 0; i < input.Length; i++)
            {
                var v = input[i];
                if ((v & 1) == 0)
                {
                    output[w++] = v;
                }
            }

            return new ValueTask<Outcome<int[]>>(Outcome<int[]>.Ok(output));
        }
    }

    private sealed record TakeFirstArgs
    {
        public int Count { get; init; }
    }

    private sealed class TakeFirstModule : IModule<TakeFirstArgs, int[], int[]>
    {
        public ValueTask<Outcome<int[]>> ExecuteAsync(ModuleContext<TakeFirstArgs, int[]> ctx)
        {
            var input = ctx.Input;
            var count = ctx.Args.Count;
            if (count <= 0)
            {
                return new ValueTask<Outcome<int[]>>(Outcome<int[]>.Ok(Array.Empty<int>()));
            }

            if (count >= input.Length)
            {
                var clone = input.Length == 0 ? Array.Empty<int>() : input.ToArray();
                return new ValueTask<Outcome<int[]>>(Outcome<int[]>.Ok(clone));
            }

            var output = new int[count];
            Array.Copy(input, output, count);
            return new ValueTask<Outcome<int[]>>(Outcome<int[]>.Ok(output));
        }
    }

    private sealed record ParseArgs;

    private sealed record ParsedQuery(string Value);

    private sealed class ParseModule : IModule<ParseArgs, string, ParsedQuery>
    {
        public ValueTask<Outcome<ParsedQuery>> ExecuteAsync(ModuleContext<ParseArgs, string> ctx)
            => new(Outcome<ParsedQuery>.Ok(new ParsedQuery(ctx.Input.Trim())));
    }

    private sealed record RecallArgs
    {
        public int Seed { get; init; }
        public int Count { get; init; }
    }

    private sealed class RecallModule : IModule<RecallArgs, ParsedQuery, int[]>
    {
        public int Executions;

        public ValueTask<Outcome<int[]>> ExecuteAsync(ModuleContext<RecallArgs, ParsedQuery> ctx)
        {
            Executions++;

            var count = ctx.Args.Count <= 0 ? 0 : ctx.Args.Count;
            var output = new int[count];
            var seed = ctx.Args.Seed + ctx.Input.Value.Length;
            for (var i = 0; i < output.Length; i++)
            {
                output[i] = seed + i;
            }

            return new ValueTask<Outcome<int[]>>(Outcome<int[]>.Ok(output));
        }
    }

    private sealed record RankArgs
    {
        public int DelayMs { get; init; }
    }

    private sealed record RankedList(int[] Items);

    private sealed class RankModule : IModule<RankArgs, int[], RankedList>
    {
        public async ValueTask<Outcome<RankedList>> ExecuteAsync(ModuleContext<RankArgs, int[]> ctx)
        {
            if (ctx.Args.DelayMs > 0)
            {
                await Task.Delay(ctx.Args.DelayMs, ctx.CancellationToken);
            }

            var items = ctx.Input.Length == 0 ? Array.Empty<int>() : ctx.Input.ToArray();
            Array.Sort(items);
            Array.Reverse(items);
            return Outcome<RankedList>.Ok(new RankedList(items));
        }
    }

    [Fact]
    public async Task Homefeed_and_Search_examples_compile_and_execute_end_to_end()
    {
        var recall = new RecallModule();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<GenerateCandidatesModule, GenerateCandidatesArgs, HomefeedRequest, int[]>(
                moduleTypeId: "hf_cg_following",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new GenerateCandidatesModule())
            .AddSingleton<GenerateCandidatesModule, GenerateCandidatesArgs, HomefeedRequest, int[]>(
                moduleTypeId: "hf_cg_trending",
                kind: "cg",
                semantics: ModuleSemantics.Idempotent,
                module: new GenerateCandidatesModule())
            .AddSingleton<FilterEvenModule, FilterEvenArgs, int[], int[]>(
                moduleTypeId: "hf_filter_even",
                kind: "filter",
                semantics: ModuleSemantics.Idempotent,
                module: new FilterEvenModule())
            .AddSingleton<TakeFirstModule, TakeFirstArgs, int[], int[]>(
                moduleTypeId: "hf_take_first",
                kind: "filter",
                semantics: ModuleSemantics.Idempotent,
                module: new TakeFirstModule())
            .AddSingleton<ParseModule, ParseArgs, string, ParsedQuery>(
                moduleTypeId: "search_parse",
                kind: "search",
                semantics: ModuleSemantics.Idempotent,
                module: new ParseModule())
            .AddSingleton<RecallModule, RecallArgs, ParsedQuery, int[]>(
                moduleTypeId: "search_recall",
                kind: "search",
                semantics: ModuleSemantics.Idempotent,
                module: recall)
            .AddSingleton<RankModule, RankArgs, int[], RankedList>(
                moduleTypeId: "search_rank",
                kind: "search",
                semantics: ModuleSemantics.Idempotent,
                module: new RankModule())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int[]>(
                flowId: "homefeed",
                declaredSlotIds: ["cg", "filters"],
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<HomefeedRequest, int[]>()
                        .Invoke(new HomefeedRequest(UserId: 1));

                    var total = 0;
                    for (var i = 0; i < outcomes.Length; i++)
                    {
                        if (outcomes[i].Outcome.IsOk)
                        {
                            total += outcomes[i].Outcome.Value.Length;
                        }
                    }

                    var combined = new int[total];
                    var offset = 0;
                    for (var i = 0; i < outcomes.Length; i++)
                    {
                        var o = outcomes[i].Outcome;
                        if (!o.IsOk)
                        {
                            continue;
                        }

                        o.Value.CopyTo(combined.AsSpan(offset));
                        offset += o.Value.Length;
                    }

                    var filtered = await ctx.Slot("filters")
                        .Pipeline<int[], int[]>()
                        .Invoke(combined);

                    return filtered;
                })
            .Flow<RankedList>(
                flowId: "search",
                declaredSlotIds: ["search_pipeline"],
                async ctx =>
                {
                    return await ctx.Slot("search_pipeline")
                        .Pipeline<string, RankedList>()
                        .Invoke("hello");
                })
            .Build();

        var guardrailsProvider = new DictGuardrailsProvider(new Dictionary<string, Dictionary<string, SlotGuardrails>>(StringComparer.Ordinal)
        {
            ["homefeed"] = new Dictionary<string, SlotGuardrails>(StringComparer.Ordinal)
            {
                ["cg"] = new SlotGuardrails
                {
                    Shape = SlotShape.Parallel<HomefeedRequest, int[]>(),
                    SafetyBudgets = new SafetyBudgets
                    {
                        MaxCallsHard = 16,
                        MaxConcurrencyHard = 16,
                        MaxTimeoutMsHard = 1000,
                    },
                    SelectionConstraints = new SelectionConstraints { AllowedKinds = ["cg"] },
                },
                ["filters"] = new SlotGuardrails
                {
                    Shape = SlotShape.Pipeline<int[], int[]>(),
                    SafetyBudgets = new SafetyBudgets
                    {
                        MaxCallsHard = 16,
                        MaxConcurrencyHard = 16,
                        MaxTimeoutMsHard = 1000,
                    },
                    SelectionConstraints = new SelectionConstraints { AllowedKinds = ["filter"] },
                },
            },
            ["search"] = new Dictionary<string, SlotGuardrails>(StringComparer.Ordinal)
            {
                ["search_pipeline"] = new SlotGuardrails
                {
                    Shape = SlotShape.Pipeline<string, RankedList>(),
                    SafetyBudgets = new SafetyBudgets
                    {
                        MaxCallsHard = 16,
                        MaxConcurrencyHard = 16,
                        MaxTimeoutMsHard = 1000,
                    },
                    SelectionConstraints = new SelectionConstraints { AllowedKinds = ["search"] },
                },
            },
        });

        var bundleJson = ReadRepoFile("artifacts/examples/m6_homefeed_search.bundle.json");
        var bundle = ArtifactBundleJson.Parse(bundleJson);

        var validate = ArtifactValidator.Validate(bundle, registry, catalog, guardrailsProvider);
        Assert.False(validate.HasErrors);

        var compile = PlanCompiler.Compile(bundle, registry, catalog, blueprintVersion: "bp", guardrailsProvider: guardrailsProvider);
        Assert.False(compile.HasErrors);

        var plan = compile.Plan!;
        var host = new FlowHost(registry, catalog);

        var attrs = new TestFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["env"] = "prod",
        });

        var flow = new FlowContext(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: DateTimeOffset.UtcNow.AddSeconds(10),
            timeProvider: TimeProvider.System,
            slotPlans: plan);

        var homefeed = await host.ExecuteAsync<int[]>("homefeed", flow);
        Assert.True(homefeed.IsOk);
        Assert.True(homefeed.Value.Length >= 0);

        var search = await host.ExecuteAsync<RankedList>("search", flow);
        Assert.True(search.IsOk);
        Assert.True(search.Value.Items.Length > 0);
        Assert.Equal(1, recall.Executions);
    }
}
