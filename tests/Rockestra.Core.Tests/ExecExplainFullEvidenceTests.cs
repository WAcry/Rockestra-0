using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainFullEvidenceTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ServiceProviderWithHost(FlowHost host) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(FlowHost) ? host : null;
    }

    private sealed record IdentityArgs;

    private sealed class UserEvidenceOverflowModule : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            var evidence = ctx.UserEvidence;
            for (var i = 0; i < 10; i++)
            {
                evidence.TryAdd($"k{i:00}", i);
            }

            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(1));
        }
    }

    private sealed class UserEvidenceRedactionModule(string secret) : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            ctx.UserEvidence.TryAdd("secret", secret);
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(1));
        }
    }

    private sealed class AttachNestedExplainModule(string nestedFlowId) : IModule<IdentityArgs, int, int>
    {
        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            var host = (FlowHost?)ctx.Services.GetService(typeof(FlowHost));
            if (host is null)
            {
                return Outcome<int>.Fail("missing_host");
            }

            var nestedFlow = new FlowContext(
                services: ctx.Services,
                cancellationToken: ctx.CancellationToken,
                deadline: ctx.Deadline,
                timeProvider: ctx.TimeProvider,
                slotPlans: ctx.Flow.SlotPlans);

            nestedFlow.EnableExecExplain(ExplainLevel.Full);

            var nestedOutcome = await host.ExecuteAsync<int>(nestedFlowId, nestedFlow);
            if (!nestedOutcome.IsOk)
            {
                return nestedOutcome;
            }

            if (nestedFlow.TryGetExecExplain(out var nestedExplain))
            {
                ctx.TryAttachNestedExecExplain(nestedExplain);
            }

            return Outcome<int>.Ok(nestedOutcome.Value);
        }
    }

    private sealed class HugeEvidenceModule(string huge) : IModule<IdentityArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<IdentityArgs, int> ctx)
        {
            ctx.UserEvidence.TryAdd("payload", huge);
            return new ValueTask<Outcome<int>>(Outcome<int>.Ok(1));
        }
    }

    [Fact]
    public async Task Full_explain_records_user_evidence_with_entry_cap_and_reports_dropped()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<UserEvidenceOverflowModule, IdentityArgs, int, int>(
                moduleTypeId: "mod",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new UserEvidenceOverflowModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "mod", args: new IdentityArgs(), enabled: true)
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

                    return outcomes[0].Outcome;
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(1),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Full);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        Assert.True(flow.TryGetExecExplain(out var explain));

        var json = ExecExplainJson.ExportJson(explain, redactionPolicy: new ExecExplainRedactionPolicy(ExecExplainRedactionMode.None));
        using var doc = JsonDocument.Parse(json);

        var call = doc.RootElement.GetProperty("slots")[0].GetProperty("calls")[0];
        var userEvidence = call.GetProperty("user_evidence");

        Assert.True(userEvidence.GetProperty("truncated").GetBoolean());
        Assert.Equal(8, userEvidence.GetProperty("entry_cap").GetInt32());
        Assert.Equal(2, userEvidence.GetProperty("dropped").GetInt32());

        var entries = userEvidence.GetProperty("entries");
        Assert.Equal(8, entries.GetArrayLength());
    }

    [Fact]
    public async Task Full_explain_redacts_user_evidence_strings_by_default_and_allows_plaintext_with_policy_none()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<UserEvidenceRedactionModule, IdentityArgs, int, int>(
                moduleTypeId: "mod",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new UserEvidenceRedactionModule(secret: "u123"))
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "mod", args: new IdentityArgs(), enabled: true)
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

                    return outcomes[0].Outcome;
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(1),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Full);

        var outcome = await host.ExecuteAsync<int>("f1", flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        Assert.True(flow.TryGetExecExplain(out var explain));

        var redactedJson = ExecExplainJson.ExportJson(explain);
        using (var redactedDoc = JsonDocument.Parse(redactedJson))
        {
            var value = redactedDoc.RootElement.GetProperty("slots")[0].GetProperty("calls")[0]
                .GetProperty("user_evidence").GetProperty("entries")[0].GetProperty("value").GetString();

            Assert.NotNull(value);
            Assert.NotEqual("u123", value);
            Assert.StartsWith("sha256:", value, StringComparison.Ordinal);
            Assert.Equal(71, value!.Length);
        }

        var plainJson = ExecExplainJson.ExportJson(explain, redactionPolicy: new ExecExplainRedactionPolicy(ExecExplainRedactionMode.None));
        using (var plainDoc = JsonDocument.Parse(plainJson))
        {
            var value = plainDoc.RootElement.GetProperty("slots")[0].GetProperty("calls")[0]
                .GetProperty("user_evidence").GetProperty("entries")[0].GetProperty("value").GetString();

            Assert.Equal("u123", value);
        }
    }

    [Fact]
    public async Task Full_explain_drops_nested_exec_explain_when_exceeding_bytes_cap()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var huge = new string('a', 128 * 1024);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AttachNestedExplainModule, IdentityArgs, int, int>(
                moduleTypeId: "outer",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AttachNestedExplainModule(nestedFlowId: "inner"))
            .AddSingleton<HugeEvidenceModule, IdentityArgs, int, int>(
                moduleTypeId: "inner_mod",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new HugeEvidenceModule(huge))
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId: "outer",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "outer", args: new IdentityArgs(), enabled: true)
                    .Build())
            .Add(
                flowId: "inner",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: "cg")
                    .Call("c1", moduleTypeId: "inner_mod", args: new IdentityArgs(), enabled: true)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "outer",
                async ctx =>
                {
                    var outcomes = await ctx.Slot("cg")
                        .Parallel<int, int>()
                        .Invoke(0);

                    return outcomes[0].Outcome;
                })
            .Flow<int>(
                flowId: "inner",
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
            services: new ServiceProviderWithHost(host),
            cancellationToken: CancellationToken.None,
            deadline: time.GetUtcNow().AddSeconds(1),
            timeProvider: time,
            slotPlans);

        flow.EnableExecExplain(ExplainLevel.Full);

        var outcome = await host.ExecuteAsync<int>("outer", flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        Assert.True(flow.TryGetExecExplain(out var explain));

        var json = ExecExplainJson.ExportJson(explain, redactionPolicy: new ExecExplainRedactionPolicy(ExecExplainRedactionMode.None));
        using var doc = JsonDocument.Parse(json);

        var nested = doc.RootElement.GetProperty("slots")[0].GetProperty("calls")[0].GetProperty("nested_exec_explain");
        Assert.False(nested.GetProperty("included").GetBoolean());
        Assert.Equal("bytes_cap", nested.GetProperty("reason").GetString());
        Assert.True(nested.GetProperty("truncated").GetBoolean());
    }
}

