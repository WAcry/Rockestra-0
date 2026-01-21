using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainRequestEvidenceTests
{
    private sealed record IdentityArgs;

    private sealed class ConstantModule(int value) : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
            => new(Outcome<int>.Ok(value));
    }

    [Fact]
    public async Task Standard_explain_exports_request_flow_deadline_and_redacted_rollout_subject()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ConstantModule, IdentityArgs, int, int>(
                moduleTypeId: "const",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ConstantModule(value: 1))
            .Build();

        var gatePolicy = new CallPolicy(
            timeoutMs: 0,
            gate: new GatePolicy(attrs: null, rollout: new GateRollout(percent: 50, hashAttr: "user_id", salt: "s1")),
            bulkhead: default,
            memo: default);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "const", args: new IdentityArgs(), enabled: true, policy: gatePolicy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return outcomes[0].Outcome.IsOk ? outcomes[0].Outcome : Outcome<int>.Ok(0);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new ServiceProviderWithFlowAttributes(new DictionaryFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["user_id"] = "u123",
            })),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(1),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Standard);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        Assert.True(flow.TryGetExecExplain(out var explain));

        var json = ExecExplainJson.ExportJson(explain);
        using var doc = JsonDocument.Parse(json);

        var request = doc.RootElement.GetProperty("request");
        Assert.Equal("f1", request.GetProperty("flow").GetString());
        Assert.Equal(1000, request.GetProperty("deadline_ms").GetInt32());

        var attrs = request.GetProperty("attrs");
        var subject = attrs.GetProperty("user_id").GetString();
        Assert.NotNull(subject);
        Assert.NotEqual("u123", subject);
        Assert.StartsWith("sha256:", subject, StringComparison.Ordinal);
        Assert.Equal(71, subject!.Length);
    }

    [Fact]
    public async Task Standard_explain_allows_plaintext_request_subject_with_no_redaction_policy()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ConstantModule, IdentityArgs, int, int>(
                moduleTypeId: "const",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ConstantModule(value: 1))
            .Build();

        var gatePolicy = new CallPolicy(
            timeoutMs: 0,
            gate: new GatePolicy(attrs: null, rollout: new GateRollout(percent: 50, hashAttr: "user_id", salt: "s1")),
            bulkhead: default,
            memo: default);

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "const", args: new IdentityArgs(), enabled: true, policy: gatePolicy)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return outcomes[0].Outcome.IsOk ? outcomes[0].Outcome : Outcome<int>.Ok(0);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new ServiceProviderWithFlowAttributes(new DictionaryFlowAttributes(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["user_id"] = "u123",
            })),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(1),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Standard);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        Assert.True(flow.TryGetExecExplain(out var explain));

        var json = ExecExplainJson.ExportJson(explain, redactionPolicy: new ExecExplainRedactionPolicy(ExecExplainRedactionMode.None));
        using var doc = JsonDocument.Parse(json);

        var attrs = doc.RootElement.GetProperty("request").GetProperty("attrs");
        Assert.Equal("u123", attrs.GetProperty("user_id").GetString());
    }

    private sealed class ServiceProviderWithFlowAttributes(IFlowAttributes attrs) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IFlowAttributes) ? attrs : null;
    }

    private sealed class DictionaryFlowAttributes(IReadOnlyDictionary<string, string> values) : IFlowAttributes
    {
        public bool TryGet(string key, out string value)
            => values.TryGetValue(key, out value!);
    }
}

