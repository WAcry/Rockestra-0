using System.Diagnostics;
using System.Text.Json;
using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainSlotOrderingTests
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

    private sealed class SnapshotOrderingController
    {
        private readonly string _firstSlotId;
        private readonly ManualResetEventSlim _start = new(initialState: false);
        private readonly ManualResetEventSlim _firstSnapshotted = new(initialState: false);

        public SnapshotOrderingController(string firstSlotId)
        {
            ArgumentException.ThrowIfNullOrEmpty(firstSlotId);
            _firstSlotId = firstSlotId;
        }

        public void WaitForStart()
        {
            if (!_start.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for slot tasks to start.");
            }
        }

        public void Start() => _start.Set();

        public void WaitForFirstSnapshotIfNeeded(string slotId)
        {
            if (string.Equals(slotId, _firstSlotId, StringComparison.Ordinal))
            {
                return;
            }

            if (!_firstSnapshotted.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for first slot snapshot.");
            }
        }

        public void SignalFirstSnapshotted(string slotId)
        {
            if (!string.Equals(slotId, _firstSlotId, StringComparison.Ordinal))
            {
                return;
            }

            _firstSnapshotted.Set();
        }
    }

    [Fact]
    public async Task ExportJson_orders_slots_deterministically_under_concurrent_snapshotting()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, IdentityArgs, int, int>(
                moduleTypeId: "mod_add_1",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule(delta: 1))
            .Build();

        var metadata = new PlanMetadata(
            planId: "plan_1",
            artifactHash: "sha256:abc",
            blueprintVersion: "bp_1",
            engineVersion: "eng_1");

        var slotIds = new[]
        {
            "a",
            "b",
            "c",
            "d",
            "z",
        };

        var planBuilder = new PlanInstanceBuilder();
        for (var i = 0; i < slotIds.Length; i++)
        {
            planBuilder.Add(
                flowId: "f1",
                slotPlan: ParallelSlotPlan
                    .Create<int, int>(slotId: slotIds[i])
                    .Call("c1", moduleTypeId: "mod_add_1", args: new IdentityArgs(), enabled: true, policy: default)
                    .Build());
        }

        var slotPlans = planBuilder.Build(metadata);

        SnapshotOrderingController? controller = null;

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId: "f1",
                async ctx =>
                {
                    var currentController = controller ?? throw new InvalidOperationException("Test controller was not set.");

                    var tasks = new Task[slotIds.Length];
                    for (var i = 0; i < slotIds.Length; i++)
                    {
                        var slotId = slotIds[i];
                        tasks[i] = Task.Run(async () =>
                        {
                            currentController.WaitForStart();
                            currentController.WaitForFirstSnapshotIfNeeded(slotId);

                            var invokeTask = ctx.Slot(slotId)
                                .Parallel<int, int>()
                                .Invoke(0);

                            currentController.SignalFirstSnapshotted(slotId);

                            var results = await invokeTask;
                            _ = results;
                        });
                    }

                    currentController.Start();
                    await Task.WhenAll(tasks);
                    return Outcome<int>.Ok(0);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        string? baselineJson = null;
        for (var iteration = 0; iteration < 30; iteration++)
        {
            Activity.Current = null;

            var firstSlotId = iteration % 2 == 0 ? "z" : "a";
            controller = new SnapshotOrderingController(firstSlotId);

            var flow = new FlowContext(
                services: new EmptyServiceProvider(),
                cancellationToken: CancellationToken.None,
                deadline: time.GetUtcNow().AddSeconds(10),
                timeProvider: time,
                slotPlans);

            flow.EnableExecExplain(ExplainLevel.Standard);

            var outcome = await host.ExecuteAsync<int>("f1", flow).AsTask();
            Assert.Equal(OutcomeKind.Ok, outcome.Kind);

            Assert.True(flow.TryGetExecExplain(out var explain));
            var json = ExecExplainJson.ExportJson(explain);

            baselineJson ??= json;
            Assert.Equal(baselineJson, json);

            using var doc = JsonDocument.Parse(json);
            var slots = doc.RootElement.GetProperty("slots");

            var slotIdList = new List<string>(capacity: slots.GetArrayLength());
            foreach (var slot in slots.EnumerateArray())
            {
                slotIdList.Add(slot.GetProperty("slot_id").GetString() ?? string.Empty);
            }

            var sorted = slotIdList.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            Assert.Equal(sorted, slotIdList);
        }
    }
}
