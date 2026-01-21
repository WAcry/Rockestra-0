using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Rockestra.Core;

public static class RockestraTelemetry
{
    public const string ActivitySourceName = "Rockestra.Core";

    public const string MeterName = "Rockestra.Core";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    public static readonly Meter Meter = new(MeterName);

    public static class ActivityNames
    {
        public const string Flow = "rockestra.flow";
        public const string Call = "rockestra.call";
        public const string Step = "rockestra.step";
    }

    public static class MetricNames
    {
        public const string FlowDurationMs = "rockestra.flow.duration_ms";
        public const string FlowOutcome = "rockestra.flow.outcome";
        public const string CallDurationMs = "rockestra.call.duration_ms";
        public const string CallOutcome = "rockestra.call.outcome";
    }

    public static class AttributeKeys
    {
        public const string FlowId = "rockestra.flow_id";
        public const string SlotId = "rockestra.slot_id";
        public const string CallId = "rockestra.call_id";
        public const string StepId = "rockestra.step_id";
        public const string ModuleTypeId = "rockestra.module_type_id";

        public const string PlanId = "rockestra.plan_id";
        public const string ArtifactHash = "rockestra.artifact_hash";
        public const string ArtifactId = "rockestra.artifact_id";
        public const string BlueprintVersion = "rockestra.blueprint_version";
        public const string EngineVersion = "rockestra.engine_version";

        public const string OutcomeKind = "rockestra.outcome_kind";
        public const string OutcomeCode = "rockestra.outcome_code";
    }

    internal static class Metrics
    {
        public static readonly Histogram<double> FlowDurationMs = Meter.CreateHistogram<double>(
            name: MetricNames.FlowDurationMs,
            unit: "ms",
            description: "Flow execution duration in milliseconds.");

        public static readonly Counter<long> FlowOutcome = Meter.CreateCounter<long>(
            name: MetricNames.FlowOutcome,
            unit: "{flow}",
            description: "Flow outcomes.");

        public static readonly Histogram<double> CallDurationMs = Meter.CreateHistogram<double>(
            name: MetricNames.CallDurationMs,
            unit: "ms",
            description: "Call/step execution duration in milliseconds.");

        public static readonly Counter<long> CallOutcome = Meter.CreateCounter<long>(
            name: MetricNames.CallOutcome,
            unit: "{call}",
            description: "Call/step outcomes.");
    }

    internal static ActivityStatusCode MapStatus(OutcomeKind outcomeKind)
        => outcomeKind switch
        {
            OutcomeKind.Ok or OutcomeKind.Fallback => ActivityStatusCode.Ok,
            OutcomeKind.Fail or OutcomeKind.Timeout or OutcomeKind.Rejected => ActivityStatusCode.Error,
            OutcomeKind.Skipped or OutcomeKind.Canceled or OutcomeKind.Unset => ActivityStatusCode.Unset,
            _ => ActivityStatusCode.Unset,
        };

    internal static string MapOutcomeKindTagValue(OutcomeKind outcomeKind)
        => outcomeKind switch
        {
            OutcomeKind.Ok => "ok",
            OutcomeKind.Fallback => "fallback",
            OutcomeKind.Skipped => "skipped",
            OutcomeKind.Canceled => "canceled",
            OutcomeKind.Timeout => "timeout",
            OutcomeKind.Rejected => "rejected",
            OutcomeKind.Fail => "fail",
            OutcomeKind.Unset => "unset",
            _ => "unset",
        };

    internal static void ApplyOutcome(Activity? activity, OutcomeKind outcomeKind, string code)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(AttributeKeys.OutcomeKind, MapOutcomeKindTagValue(outcomeKind));
        if (!string.IsNullOrEmpty(code))
        {
            activity.SetTag(AttributeKeys.OutcomeCode, code);
        }

        activity.SetStatus(MapStatus(outcomeKind));
    }

    internal static void ApplyPlanMetadata(Activity? activity, in PlanMetadata metadata)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(AttributeKeys.PlanId, metadata.PlanId);
        activity.SetTag(AttributeKeys.ArtifactHash, metadata.ArtifactHash);
        activity.SetTag(AttributeKeys.BlueprintVersion, metadata.BlueprintVersion);
        activity.SetTag(AttributeKeys.EngineVersion, metadata.EngineVersion);
        if (metadata.ArtifactId is not null)
        {
            activity.SetTag(AttributeKeys.ArtifactId, metadata.ArtifactId);
        }
    }

    internal static void RecordException(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        var tags = new ActivityTagsCollection
        {
            { "exception.type", exception.GetType().FullName },
            { "exception.message", exception.Message },
        };

        activity.AddEvent(new ActivityEvent("exception", tags: tags));
    }

    internal static void RecordFlowMetrics(double durationMs, OutcomeKind outcomeKind)
    {
        if (Metrics.FlowOutcome.Enabled)
        {
            var tags = new TagList
            {
                { AttributeKeys.OutcomeKind, MapOutcomeKindTagValue(outcomeKind) },
            };
            Metrics.FlowOutcome.Add(1, tags);
        }

        if (Metrics.FlowDurationMs.Enabled)
        {
            var tags = new TagList
            {
                { AttributeKeys.OutcomeKind, MapOutcomeKindTagValue(outcomeKind) },
            };
            Metrics.FlowDurationMs.Record(durationMs, tags);
        }
    }

    internal static void RecordCallMetrics(double durationMs, OutcomeKind outcomeKind)
    {
        if (Metrics.CallOutcome.Enabled)
        {
            var tags = new TagList
            {
                { AttributeKeys.OutcomeKind, MapOutcomeKindTagValue(outcomeKind) },
            };
            Metrics.CallOutcome.Add(1, tags);
        }

        if (Metrics.CallDurationMs.Enabled)
        {
            var tags = new TagList
            {
                { AttributeKeys.OutcomeKind, MapOutcomeKindTagValue(outcomeKind) },
            };
            Metrics.CallDurationMs.Record(durationMs, tags);
        }
    }
}

