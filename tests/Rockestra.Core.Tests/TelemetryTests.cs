using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Rockestra.Core.Tests;

public sealed class TelemetryTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private const string InnerActivitySourceName = "Rockestra.Core.Tests.Inner";
    private const string InnerActivityTagKey = "test.inner_id";
    private static readonly ActivitySource InnerActivitySource = new(InnerActivitySourceName);

    private readonly record struct CapturedMeasurement(string InstrumentName, object Value, KeyValuePair<string, object?>[] Tags);

    private static bool HasTag(KeyValuePair<string, object?>[] tags, string key, object? value)
    {
        for (var i = 0; i < tags.Length; i++)
        {
            var kv = tags[i];
            if (string.Equals(kv.Key, key, StringComparison.Ordinal) && Equals(kv.Value, value))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record AddArgs(int Delta);

    private sealed class AddModule : IModule<AddArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<AddArgs, int> ctx)
            => new(Outcome<int>.Ok(ctx.Input + ctx.Args.Delta));
    }

    private sealed record ParseArgs(int Add);

    private sealed class ParseModule : IModule<ParseArgs, string, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<ParseArgs, string> ctx)
            => int.TryParse(ctx.Input, out var value)
                ? new ValueTask<Outcome<int>>(Outcome<int>.Ok(value + ctx.Args.Add))
                : new ValueTask<Outcome<int>>(Outcome<int>.Fail("bad_input"));
    }

    private sealed record FailArgs(string Code);

    private sealed class FailModule : IModule<FailArgs, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<FailArgs, int> ctx)
            => new(Outcome<int>.Fail(ctx.Args.Code));
    }

    private sealed record WaitArgs(int DelayMs);

    private sealed class WaitModule : IModule<WaitArgs, int, int>
    {
        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<WaitArgs, int> ctx)
        {
            await Task.Delay(ctx.Args.DelayMs, ctx.CancellationToken);
            return Outcome<int>.Ok(ctx.Input);
        }
    }

    private sealed record InnerActivityArgs(string InnerId);

    private sealed class InnerActivityModule : IModule<InnerActivityArgs, int, int>
    {
        public async ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<InnerActivityArgs, int> ctx)
        {
            await Task.Yield();

            using var activity = InnerActivitySource.StartActivity("inner", ActivityKind.Internal);
            activity?.SetTag(InnerActivityTagKey, ctx.Args.InnerId);

            return Outcome<int>.Ok(ctx.Input);
        }
    }

    [Fact]
    public async Task Parallel_call_tracing_emits_flow_and_call_spans_and_metrics()
    {
        var flowId = $"f_{Guid.NewGuid():N}";
        var slotId = $"s_{Guid.NewGuid():N}";
        var callOkId = $"c_ok_{Guid.NewGuid():N}";
        var callDisabledId = $"c_disabled_{Guid.NewGuid():N}";

        var metadata = new PlanMetadata(
            planId: $"p_{Guid.NewGuid():N}",
            artifactHash: $"h_{Guid.NewGuid():N}",
            blueprintVersion: "bp_v1",
            engineVersion: "eng_v1",
            artifactId: $"a_{Guid.NewGuid():N}");

        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source => string.Equals(source.Name, RockestraTelemetry.ActivitySourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivities.Enqueue(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, RockestraTelemetry.MeterName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.Start();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<AddModule, AddArgs, int, int>(
                moduleTypeId: "add",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new AddModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId,
                ParallelSlotPlan
                    .Create<int, int>(slotId)
                    .Call(callOkId, moduleTypeId: "add", args: new AddArgs(Delta: 1), enabled: true)
                    .Call(callDisabledId, moduleTypeId: "add", args: new AddArgs(Delta: 2), enabled: false)
                    .Build())
            .Build(metadata);

        var registry = new FlowRegistryBuilder()
            .Flow<CallOutcome<int>[]>(
                flowId,
                async ctx =>
                {
                    var outcomes = await ctx.Slot(slotId)
                        .Parallel<int, int>()
                        .Invoke(41);
                    return Outcome<CallOutcome<int>[]>.Ok(outcomes);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<CallOutcome<int>[]>(flowId, flow);
        Assert.True(outcome.IsOk);

        var stopped = stoppedActivities.ToArray();
        var measured = measurements.ToArray();

        var flowActivities = stopped
            .Where(a => string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Flow, StringComparison.Ordinal))
            .Where(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId))
            .ToArray();
        Assert.Single(flowActivities);

        var flowActivity = flowActivities[0];
        Assert.Equal(ActivityStatusCode.Ok, flowActivity.Status);
        Assert.Equal(metadata.PlanId, flowActivity.GetTagItem(RockestraTelemetry.AttributeKeys.PlanId));
        Assert.Equal(metadata.ArtifactHash, flowActivity.GetTagItem(RockestraTelemetry.AttributeKeys.ArtifactHash));
        Assert.Equal(metadata.BlueprintVersion, flowActivity.GetTagItem(RockestraTelemetry.AttributeKeys.BlueprintVersion));
        Assert.Equal(metadata.EngineVersion, flowActivity.GetTagItem(RockestraTelemetry.AttributeKeys.EngineVersion));
        Assert.Equal(metadata.ArtifactId, flowActivity.GetTagItem(RockestraTelemetry.AttributeKeys.ArtifactId));

        var callActivities = stopped
            .Where(a => string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Call, StringComparison.Ordinal))
            .Where(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId))
            .ToArray();
        Assert.Equal(2, callActivities.Length);

        var okCall = callActivities.Single(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.CallId), callOkId));
        Assert.Equal(flowActivity.TraceId, okCall.TraceId);
        Assert.Equal(flowActivity.SpanId, okCall.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Ok, okCall.Status);
        Assert.Equal("ok", okCall.GetTagItem(RockestraTelemetry.AttributeKeys.OutcomeKind));

        var skippedCall = callActivities.Single(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.CallId), callDisabledId));
        Assert.Equal(flowActivity.TraceId, skippedCall.TraceId);
        Assert.Equal(flowActivity.SpanId, skippedCall.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Unset, skippedCall.Status);
        Assert.Equal("skipped", skippedCall.GetTagItem(RockestraTelemetry.AttributeKeys.OutcomeKind));
        Assert.Equal(OutcomeCodes.Disabled, skippedCall.GetTagItem(RockestraTelemetry.AttributeKeys.OutcomeCode));

        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.FlowDurationMs, StringComparison.Ordinal));
        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.CallDurationMs, StringComparison.Ordinal));
        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.FlowOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "ok"));
        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.CallOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "ok"));
        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.CallOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "skipped"));
    }

    [Fact]
    public async Task Parallel_call_span_is_parent_of_module_inner_activity()
    {
        var flowId = $"f_{Guid.NewGuid():N}";
        var slotId = $"s_{Guid.NewGuid():N}";
        var callId = $"c_{Guid.NewGuid():N}";
        var innerId = $"i_{Guid.NewGuid():N}";

        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, RockestraTelemetry.ActivitySourceName, StringComparison.Ordinal) ||
                string.Equals(source.Name, InnerActivitySourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivities.Enqueue(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<InnerActivityModule, InnerActivityArgs, int, int>(
                moduleTypeId: "inner",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new InnerActivityModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId,
                ParallelSlotPlan
                    .Create<int, int>(slotId)
                    .Call(callId, moduleTypeId: "inner", args: new InnerActivityArgs(innerId), enabled: true)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId,
                async ctx =>
                {
                    var outcomes = await ctx.Slot(slotId)
                        .Parallel<int, int>()
                        .Invoke(41);

                    return outcomes[0].Outcome;
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>(flowId, flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        var stopped = stoppedActivities.ToArray();

        var flowActivity = stopped.Single(a =>
            string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Flow, StringComparison.Ordinal) &&
            Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId));

        var callActivity = stopped.Single(a =>
            string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Call, StringComparison.Ordinal) &&
            Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.CallId), callId));

        var innerActivity = stopped.Single(a =>
            string.Equals(a.OperationName, "inner", StringComparison.Ordinal) &&
            Equals(a.GetTagItem(InnerActivityTagKey), innerId));

        Assert.Equal(flowActivity.TraceId, innerActivity.TraceId);
        Assert.Equal(callActivity.SpanId, innerActivity.ParentSpanId);
        Assert.NotEqual(flowActivity.SpanId, innerActivity.ParentSpanId);
    }

    [Fact]
    public async Task Pipeline_step_tracing_emits_step_spans_and_fail_maps_to_error()
    {
        var flowId = $"f_{Guid.NewGuid():N}";
        var slotId = $"s_{Guid.NewGuid():N}";
        var parseStepId = $"parse_{Guid.NewGuid():N}";
        var failStepId = $"fail_{Guid.NewGuid():N}";

        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source => string.Equals(source.Name, RockestraTelemetry.ActivitySourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivities.Enqueue(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, RockestraTelemetry.MeterName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.Start();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<ParseModule, ParseArgs, string, int>(
                moduleTypeId: "parse",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new ParseModule())
            .AddSingleton<FailModule, FailArgs, int, int>(
                moduleTypeId: "fail",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new FailModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId,
                PipelineSlotPlan
                    .Create<string>(slotId)
                    .Step<ParseArgs, int>(parseStepId, moduleTypeId: "parse", args: new ParseArgs(Add: 0))
                    .Step(failStepId, moduleTypeId: "fail", args: new FailArgs(Code: "nope"))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId,
                async ctx =>
                {
                    var outcome = await ctx.Slot(slotId)
                        .Pipeline<string, int>()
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

        var outcome = await host.ExecuteAsync<int>(flowId, flow);
        Assert.Equal(OutcomeKind.Fail, outcome.Kind);

        var stopped = stoppedActivities.ToArray();
        var measured = measurements.ToArray();

        var flowActivity = stopped
            .Single(a =>
                string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Flow, StringComparison.Ordinal) &&
                Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId));
        Assert.Equal(ActivityStatusCode.Error, flowActivity.Status);

        var stepActivities = stopped
            .Where(a => string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Step, StringComparison.Ordinal))
            .Where(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId))
            .ToArray();
        Assert.Equal(2, stepActivities.Length);

        var parseStep = stepActivities.Single(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.StepId), parseStepId));
        Assert.Equal(flowActivity.TraceId, parseStep.TraceId);
        Assert.Equal(flowActivity.SpanId, parseStep.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Ok, parseStep.Status);

        var failStep = stepActivities.Single(a => Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.StepId), failStepId));
        Assert.Equal(flowActivity.TraceId, failStep.TraceId);
        Assert.Equal(flowActivity.SpanId, failStep.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Error, failStep.Status);

        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.FlowOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "fail"));
        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.CallOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "fail"));
    }

    [Fact]
    public async Task Pipeline_step_span_is_parent_of_module_inner_activity()
    {
        var flowId = $"f_{Guid.NewGuid():N}";
        var slotId = $"s_{Guid.NewGuid():N}";
        var stepId = $"step_{Guid.NewGuid():N}";
        var innerId = $"i_{Guid.NewGuid():N}";

        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, RockestraTelemetry.ActivitySourceName, StringComparison.Ordinal) ||
                string.Equals(source.Name, InnerActivitySourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivities.Enqueue(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<InnerActivityModule, InnerActivityArgs, int, int>(
                moduleTypeId: "inner",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new InnerActivityModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId,
                PipelineSlotPlan
                    .Create<int>(slotId)
                    .Step<InnerActivityArgs>(stepId, moduleTypeId: "inner", args: new InnerActivityArgs(innerId))
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId,
                async ctx => await ctx.Slot(slotId)
                    .Pipeline<int, int>()
                    .Invoke(41))
            .Build();

        var host = new FlowHost(registry, catalog);

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>(flowId, flow);
        Assert.Equal(OutcomeKind.Ok, outcome.Kind);

        var stopped = stoppedActivities.ToArray();

        var flowActivity = stopped.Single(a =>
            string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Flow, StringComparison.Ordinal) &&
            Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId));

        var stepActivity = stopped.Single(a =>
            string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Step, StringComparison.Ordinal) &&
            Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.StepId), stepId));

        var innerActivity = stopped.Single(a =>
            string.Equals(a.OperationName, "inner", StringComparison.Ordinal) &&
            Equals(a.GetTagItem(InnerActivityTagKey), innerId));

        Assert.Equal(flowActivity.TraceId, innerActivity.TraceId);
        Assert.Equal(stepActivity.SpanId, innerActivity.ParentSpanId);
        Assert.NotEqual(flowActivity.SpanId, innerActivity.ParentSpanId);
    }

    [Fact]
    public async Task Canceled_outcome_is_not_marked_as_error()
    {
        var flowId = $"f_{Guid.NewGuid():N}";
        var slotId = $"s_{Guid.NewGuid():N}";
        var callId = $"c_{Guid.NewGuid():N}";

        var stoppedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source => string.Equals(source.Name, RockestraTelemetry.ActivitySourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivities.Enqueue(activity),
        };
        ActivitySource.AddActivityListener(activityListener);

        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, RockestraTelemetry.MeterName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.Start();

        var catalog = new ModuleCatalogBuilder()
            .AddSingleton<WaitModule, WaitArgs, int, int>(
                moduleTypeId: "wait",
                kind: "test",
                semantics: ModuleSemantics.Idempotent,
                module: new WaitModule())
            .Build();

        var slotPlans = new PlanInstanceBuilder()
            .Add(
                flowId,
                ParallelSlotPlan
                    .Create<int, int>(slotId)
                    .Call(callId, moduleTypeId: "wait", args: new WaitArgs(DelayMs: 10_000), enabled: true)
                    .Build())
            .Build();

        var registry = new FlowRegistryBuilder()
            .Flow<int>(
                flowId,
                async ctx =>
                {
                    var outcomes = await ctx.Slot(slotId)
                        .Parallel<int, int>()
                        .Invoke(41);

                    return outcomes.Length > 0 && outcomes[0].Outcome.Kind == OutcomeKind.Canceled
                        ? Outcome<int>.Canceled()
                        : Outcome<int>.Ok(outcomes[0].Outcome.Value);
                })
            .Build();

        var host = new FlowHost(registry, catalog);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var flow = new FlowContext(
            services: new EmptyServiceProvider(),
            cancellationToken: cts.Token,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System,
            slotPlans);

        var outcome = await host.ExecuteAsync<int>(flowId, flow);
        Assert.Equal(OutcomeKind.Canceled, outcome.Kind);

        var stopped = stoppedActivities.ToArray();
        var measured = measurements.ToArray();

        var flowActivity = stopped
            .Single(a =>
                string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Flow, StringComparison.Ordinal) &&
                Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.FlowId), flowId));
        Assert.Equal(ActivityStatusCode.Unset, flowActivity.Status);

        var callActivity = stopped
            .Single(a =>
                string.Equals(a.OperationName, RockestraTelemetry.ActivityNames.Call, StringComparison.Ordinal) &&
                Equals(a.GetTagItem(RockestraTelemetry.AttributeKeys.CallId), callId));
        Assert.Equal(flowActivity.TraceId, callActivity.TraceId);
        Assert.Equal(flowActivity.SpanId, callActivity.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Unset, callActivity.Status);

        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.FlowOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "canceled"));
        Assert.Contains(measured, m =>
            string.Equals(m.InstrumentName, RockestraTelemetry.MetricNames.CallOutcome, StringComparison.Ordinal) &&
            HasTag(m.Tags, RockestraTelemetry.AttributeKeys.OutcomeKind, "canceled"));
    }
}
