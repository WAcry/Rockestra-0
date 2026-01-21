using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Rockestra.Core;

public static class ExecExplainJson
{
    private static readonly JsonWriterOptions s_writerOptions = new()
    {
        Indented = true,
        SkipValidation = true,
    };

    public static string ExportJson(ExecutionExplain explain)
    {
        ArgumentNullException.ThrowIfNull(explain);

        var buffer = new ArrayBufferWriter<byte>(initialCapacity: 4 * 1024);
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            Write(writer, explain);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, ExecutionExplain explain)
    {
        writer.WriteStartObject();

        writer.WriteStartObject("plan");
        writer.WriteString("plan_id", explain.PlanMetadata.PlanId);
        writer.WriteString("artifact_hash", explain.PlanMetadata.ArtifactHash);
        writer.WriteString("blueprint_version", explain.PlanMetadata.BlueprintVersion);
        writer.WriteString("engine_version", explain.PlanMetadata.EngineVersion);
        writer.WriteEndObject();

        writer.WriteStartArray("overlays");
        var appliedOverlays = explain.PlanMetadata.AppliedOverlays;
        for (var i = 0; i < appliedOverlays.Count; i++)
        {
            writer.WriteStartObject();

            var overlay = appliedOverlays[i];
            writer.WriteString("layer", overlay.Layer);
            writer.WriteString("overlay_id", overlay.OverlayId);

            if (!string.IsNullOrEmpty(overlay.OverlayHash))
            {
                writer.WriteString("overlay_hash", overlay.OverlayHash);
            }

            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartObject("trace");
        writer.WriteString("trace_id", explain.TraceId);
        writer.WriteString("span_id", explain.SpanId);
        writer.WriteEndObject();

        writer.WriteString("level", ToLowerString(explain.Level));

        var truncated = explain.Truncated;
        writer.WriteBoolean("truncated", truncated);

        if (truncated)
        {
            writer.WriteStartObject("truncation");
            writer.WriteString("reason", ToLowerString(explain.GetPrimaryTruncationCause()));
            writer.WriteEndObject();
        }

        writer.WriteStartArray("slots");
        var slots = explain.Slots;
        if (slots.Count == 1)
        {
            WriteSlot(writer, slots[0]);
        }
        else if (slots.Count > 1)
        {
            var ordered = new ExecExplainSlot[slots.Count];
            for (var i = 0; i < slots.Count; i++)
            {
                ordered[i] = slots[i];
            }

            Array.Sort(ordered, static (a, b) => StringComparer.Ordinal.Compare(a.SlotId, b.SlotId));

            for (var i = 0; i < ordered.Length; i++)
            {
                WriteSlot(writer, ordered[i]);
            }
        }
        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    private static void WriteSlot(Utf8JsonWriter writer, ExecExplainSlot slot)
    {
        writer.WriteStartObject();
        writer.WriteString("slot_id", slot.SlotId);
        writer.WriteString("kind", ToLowerString(slot.Kind));
        writer.WriteNumber("max_concurrency", slot.MaxConcurrency);

        var nodes = slot.Nodes;
        if (slot.Kind == SlotKind.Parallel)
        {
            writer.WriteStartArray("calls");
            for (var i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].NodeKind != ExecExplainNodeKind.Call)
                {
                    continue;
                }

                WriteCall(writer, in nodes[i]);
            }
            writer.WriteEndArray();
        }
        else if (slot.Kind == SlotKind.Pipeline)
        {
            writer.WriteStartArray("steps");
            for (var i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].NodeKind != ExecExplainNodeKind.Step)
                {
                    continue;
                }

                WriteStep(writer, in nodes[i]);
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteCall(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("call_id", node.Id);
        writer.WriteString("module_type_id", node.ModuleTypeId);
        writer.WriteBoolean("enabled", node.Enabled);
        writer.WriteNumber("latency_ms", node.LatencyMs);

        WriteOutcome(writer, in node);

        WriteWinner(writer, in node);
        WriteAttempts(writer, in node);

        writer.WriteEndObject();
    }

    private static void WriteStep(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("step_id", node.Id);
        writer.WriteString("module_type_id", node.ModuleTypeId);
        writer.WriteBoolean("enabled", node.Enabled);
        writer.WriteNumber("latency_ms", node.LatencyMs);

        WriteOutcome(writer, in node);

        WriteWinner(writer, in node);
        WriteAttempts(writer, in node);

        writer.WriteEndObject();
    }

    private static void WriteWinner(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        var winner = node.WinnerAttemptOrdinal;
        if (winner > 0)
        {
            writer.WriteNumber("winner_attempt_ordinal", winner);
        }
    }

    private static void WriteOutcome(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject("outcome");
        writer.WriteString("kind", ToLowerString(node.OutcomeKind));

        var code = node.OutcomeCode;
        if (!string.IsNullOrEmpty(code))
        {
            writer.WriteString("code", code);
        }

        writer.WriteEndObject();
    }

    private static void WriteAttempts(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartArray("attempts");

        var attempts = node.Attempts;
        var maxOrdinal = node.MaxAttemptOrdinal;
        var max = Math.Min(maxOrdinal, attempts.Length);

        for (var i = 0; i < max; i++)
        {
            ref readonly var attempt = ref attempts[i];
            if (!attempt.IsStarted)
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteNumber("ordinal", i + 1);
            writer.WriteString("kind", ToLowerString(attempt.Kind));
            writer.WriteNumber("latency_ms", attempt.LatencyMs);

            if (attempt.Kind == AttemptKind.Hedge && attempt.IsHedgeTriggered)
            {
                writer.WriteStartObject("hedge");
                writer.WriteNumber("delay_ms", attempt.HedgeDelayMs);
                writer.WriteNumber("triggered_after_ms", attempt.HedgeTriggeredAfterMs);
                writer.WriteEndObject();
            }

            writer.WriteStartObject("outcome");
            writer.WriteString("kind", ToLowerString(attempt.OutcomeKind));

            if (!string.IsNullOrEmpty(attempt.OutcomeCode))
            {
                writer.WriteString("code", attempt.OutcomeCode);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static string ToLowerString(ExplainLevel level)
        => level switch
        {
            ExplainLevel.None => "none",
            ExplainLevel.Basic => "basic",
            ExplainLevel.Standard => "standard",
            _ => level.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(SlotKind kind)
        => kind switch
        {
            SlotKind.Unset => "unset",
            SlotKind.Parallel => "parallel",
            SlotKind.Pipeline => "pipeline",
            _ => kind.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(OutcomeKind kind)
        => kind switch
        {
            OutcomeKind.Ok => "ok",
            OutcomeKind.Fallback => "fallback",
            OutcomeKind.Fail => "fail",
            OutcomeKind.Timeout => "timeout",
            OutcomeKind.Rejected => "rejected",
            OutcomeKind.Skipped => "skipped",
            OutcomeKind.Canceled => "canceled",
            OutcomeKind.Unset => "unset",
            _ => kind.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(AttemptKind kind)
        => kind switch
        {
            AttemptKind.Initial => "initial",
            AttemptKind.Retry => "retry",
            AttemptKind.Hedge => "hedge",
            _ => kind.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainTruncationCause cause)
        => cause switch
        {
            ExecExplainTruncationCause.MaxSlots => "max_slots",
            ExecExplainTruncationCause.MaxNodesPerSlot => "max_nodes_per_slot",
            ExecExplainTruncationCause.MaxAttemptEventsTotal => "max_attempt_events_total",
            _ => cause.ToString().ToLowerInvariant(),
        };
}
