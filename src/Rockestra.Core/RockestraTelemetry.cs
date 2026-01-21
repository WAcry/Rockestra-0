using System.Collections.Concurrent;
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

        public const string ModuleKind = "rockestra.module_kind";
        public const string Semantics = "rockestra.semantics";
        public const string Enabled = "rockestra.enabled";
        public const string GateDecision = "rockestra.gate_decision";
        public const string MemoDecision = "rockestra.memo_decision";
        public const string BulkheadDecision = "rockestra.bulkhead_decision";
        public const string EffectiveTimeoutMs = "rockestra.effective_timeout_ms";
        public const string RetryMaxAttempts = "rockestra.retry_max_attempts";
        public const string RetryOn = "rockestra.retry_on";
        public const string HedgeDelayMs = "rockestra.hedge_delay_ms";
        public const string HedgeMaxHedges = "rockestra.hedge_max_hedges";

        public const string PlanId = "rockestra.plan_id";
        public const string ArtifactHash = "rockestra.artifact_hash";
        public const string ArtifactId = "rockestra.artifact_id";
        public const string BlueprintVersion = "rockestra.blueprint_version";
        public const string EngineVersion = "rockestra.engine_version";

        public const string OutcomeKind = "rockestra.outcome_kind";
        public const string OutcomeCode = "rockestra.outcome_code";
    }

    internal static class TagValues
    {
        public const string Disabled = "disabled";
        public const string NotEvaluated = "not_evaluated";

        public const string In = "in";
        public const string Out = "out";

        public const string Hit = "hit";
        public const string Miss = "miss";

        public const string Accepted = "accepted";
        public const string Rejected = "rejected";
    }

    internal static class BoxedTagValues
    {
        internal static readonly object True = true;
        internal static readonly object False = false;

        private static readonly object[] Int32Small = CreateInt32SmallCache();
        private static readonly ConcurrentDictionary<int, object> Int32Cache = new();

        internal static object Bool(bool value) => value ? True : False;

        internal static object Int32(int value)
        {
            if ((uint)value < (uint)Int32Small.Length)
            {
                return Int32Small[value];
            }

            return Int32Cache.GetOrAdd(value, static v => v);
        }

        private static object[] CreateInt32SmallCache()
        {
            var cache = new object[65];
            for (var i = 0; i < cache.Length; i++)
            {
                cache[i] = i;
            }

            return cache;
        }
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

    internal static string MapSemanticsTagValue(ModuleSemantics semantics)
        => semantics switch
        {
            ModuleSemantics.Idempotent => "idempotent",
            ModuleSemantics.AtMostOnce => "at_most_once",
            ModuleSemantics.Unset => "unset",
            _ => "unset",
        };

    internal static string MapRetryOnTagValue(RetryOn on)
        => on switch
        {
            RetryOn.None => "none",
            RetryOn.Timeout => "timeout",
            RetryOn.Rejected => "rejected",
            RetryOn.Fail => "fail",
            RetryOn.Timeout | RetryOn.Rejected => "timeout|rejected",
            RetryOn.Timeout | RetryOn.Fail => "timeout|fail",
            RetryOn.Rejected | RetryOn.Fail => "rejected|fail",
            RetryOn.Timeout | RetryOn.Rejected | RetryOn.Fail => "timeout|rejected|fail",
            _ => "none",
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

    internal struct CallStepTelemetryTags
    {
        public string ModuleKind;
        public string Semantics;
        public bool Enabled;
        public string GateDecision;
        public string MemoDecision;
        public string BulkheadDecision;
        public bool BulkheadAttempted;
        public int EffectiveTimeoutMs;
        public int RetryMaxAttempts;
        public string RetryOn;
        public int HedgeDelayMs;
        public int HedgeMaxHedges;
    }

    internal static void ApplyCallStepTags(Activity? activity, in CallStepTelemetryTags tags)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag(AttributeKeys.ModuleKind, tags.ModuleKind);
        activity.SetTag(AttributeKeys.Semantics, tags.Semantics);
        activity.SetTag(AttributeKeys.Enabled, BoxedTagValues.Bool(tags.Enabled));
        activity.SetTag(AttributeKeys.GateDecision, tags.GateDecision);
        activity.SetTag(AttributeKeys.MemoDecision, tags.MemoDecision);
        activity.SetTag(AttributeKeys.BulkheadDecision, tags.BulkheadDecision);
        activity.SetTag(AttributeKeys.EffectiveTimeoutMs, BoxedTagValues.Int32(tags.EffectiveTimeoutMs));
        activity.SetTag(AttributeKeys.RetryMaxAttempts, BoxedTagValues.Int32(tags.RetryMaxAttempts));
        activity.SetTag(AttributeKeys.RetryOn, tags.RetryOn);
        activity.SetTag(AttributeKeys.HedgeDelayMs, BoxedTagValues.Int32(tags.HedgeDelayMs));
        activity.SetTag(AttributeKeys.HedgeMaxHedges, BoxedTagValues.Int32(tags.HedgeMaxHedges));
    }

    internal static void RecordCallMetrics(double durationMs, OutcomeKind outcomeKind, in CallStepTelemetryTags tags)
    {
        if (!Metrics.CallOutcome.Enabled && !Metrics.CallDurationMs.Enabled)
        {
            return;
        }

        var metricTags = new TagList
        {
            { AttributeKeys.OutcomeKind, MapOutcomeKindTagValue(outcomeKind) },
            { AttributeKeys.ModuleKind, tags.ModuleKind },
            { AttributeKeys.Semantics, tags.Semantics },
            { AttributeKeys.Enabled, BoxedTagValues.Bool(tags.Enabled) },
            { AttributeKeys.GateDecision, tags.GateDecision },
            { AttributeKeys.MemoDecision, tags.MemoDecision },
            { AttributeKeys.BulkheadDecision, tags.BulkheadDecision },
            { AttributeKeys.EffectiveTimeoutMs, BoxedTagValues.Int32(tags.EffectiveTimeoutMs) },
            { AttributeKeys.RetryMaxAttempts, BoxedTagValues.Int32(tags.RetryMaxAttempts) },
            { AttributeKeys.RetryOn, tags.RetryOn },
            { AttributeKeys.HedgeDelayMs, BoxedTagValues.Int32(tags.HedgeDelayMs) },
            { AttributeKeys.HedgeMaxHedges, BoxedTagValues.Int32(tags.HedgeMaxHedges) },
        };

        if (Metrics.CallOutcome.Enabled)
        {
            Metrics.CallOutcome.Add(1, metricTags);
        }

        if (Metrics.CallDurationMs.Enabled)
        {
            Metrics.CallDurationMs.Record(durationMs, metricTags);
        }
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
}
