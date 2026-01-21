using System.Buffers;
using System.Security.Cryptography;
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
        => ExportJson(explain, redactionPolicy: default);

    public static string ExportJson(ExecutionExplain explain, ExecExplainRedactionPolicy redactionPolicy)
    {
        ArgumentNullException.ThrowIfNull(explain);

        var buffer = new ArrayBufferWriter<byte>(initialCapacity: 4 * 1024);
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            Write(writer, explain, redactionPolicy);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, ExecutionExplain explain, ExecExplainRedactionPolicy redactionPolicy)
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

        if (explain.Level >= ExplainLevel.Standard)
        {
            WriteRequest(writer, explain, redactionPolicy);
        }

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
            WriteSlot(writer, slots[0], explain.Level);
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
                WriteSlot(writer, ordered[i], explain.Level);
            }
        }
        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    private static void WriteRequest(Utf8JsonWriter writer, ExecutionExplain explain, ExecExplainRedactionPolicy redactionPolicy)
    {
        writer.WriteStartObject("request");
        writer.WriteString("flow", explain.RequestFlowId);
        writer.WriteNumber("deadline_ms", explain.RequestDeadlineMs);

        writer.WriteStartObject("attrs");

        var attrs = explain.GetRequestAttrsSnapshot();
        if (attrs.Length == 1)
        {
            WriteRequestAttr(writer, attrs[0].Key, attrs[0].Value, redactionPolicy);
        }
        else if (attrs.Length > 1)
        {
            Array.Sort(attrs, static (a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));

            for (var i = 0; i < attrs.Length; i++)
            {
                WriteRequestAttr(writer, attrs[i].Key, attrs[i].Value, redactionPolicy);
            }
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteRequestAttr(Utf8JsonWriter writer, string key, string? value, ExecExplainRedactionPolicy redactionPolicy)
    {
        writer.WritePropertyName(key);

        if (string.IsNullOrEmpty(value))
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(Redact(value, redactionPolicy));
    }

    private static string Redact(string value, ExecExplainRedactionPolicy policy)
        => policy.Mode switch
        {
            ExecExplainRedactionMode.None => value,
            ExecExplainRedactionMode.Redacted => "[redacted]",
            _ => HashSha256(value),
        };

    private static string HashSha256(string value)
    {
        var utf8ByteCount = Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        var utf8 = utf8ByteCount <= 256
            ? stackalloc byte[utf8ByteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(utf8ByteCount)).AsSpan(0, utf8ByteCount);

        Encoding.UTF8.GetBytes(value.AsSpan(), utf8);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8, hash);

        Span<char> chars = stackalloc char[71];
        chars[0] = 's';
        chars[1] = 'h';
        chars[2] = 'a';
        chars[3] = '2';
        chars[4] = '5';
        chars[5] = '6';
        chars[6] = ':';

        WriteHexLower(hash, chars[7..]);
        var result = new string(chars);

        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return result;
    }

    private static void WriteHexLower(ReadOnlySpan<byte> bytes, Span<char> destination)
    {
        const string Hex = "0123456789abcdef";

        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            destination[i * 2] = Hex[b >> 4];
            destination[i * 2 + 1] = Hex[b & 0xF];
        }
    }

    private static void WriteSlot(Utf8JsonWriter writer, ExecExplainSlot slot, ExplainLevel level)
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

                WriteCall(writer, in nodes[i], level);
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

                WriteStep(writer, in nodes[i], level);
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteCall(Utf8JsonWriter writer, in ExecExplainNode node, ExplainLevel level)
    {
        writer.WriteStartObject();
        writer.WriteString("call_id", node.Id);
        writer.WriteString("module_type_id", node.ModuleTypeId);
        writer.WriteBoolean("enabled", node.Enabled);

        if (level >= ExplainLevel.Standard)
        {
            WriteEffectivePolicies(writer, in node);
            WriteGate(writer, in node);
            WriteMemo(writer, in node);
            WriteBulkhead(writer, in node);
            WriteShadow(writer, in node);
        }

        writer.WriteNumber("latency_ms", node.LatencyMs);

        WriteOutcome(writer, in node);

        WriteWinner(writer, in node);
        WriteAttempts(writer, in node);

        writer.WriteEndObject();
    }

    private static void WriteStep(Utf8JsonWriter writer, in ExecExplainNode node, ExplainLevel level)
    {
        writer.WriteStartObject();
        writer.WriteString("step_id", node.Id);
        writer.WriteString("module_type_id", node.ModuleTypeId);
        writer.WriteBoolean("enabled", node.Enabled);

        if (level >= ExplainLevel.Standard)
        {
            WriteEffectivePolicies(writer, in node);
            WriteGate(writer, in node);
            WriteMemo(writer, in node);
            WriteBulkhead(writer, in node);
            WriteShadow(writer, in node);
        }

        writer.WriteNumber("latency_ms", node.LatencyMs);

        WriteOutcome(writer, in node);

        WriteWinner(writer, in node);
        WriteAttempts(writer, in node);

        writer.WriteEndObject();
    }

    private static void WriteEffectivePolicies(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject("effective_policies");

        writer.WriteNumber("timeout_ms", node.EffectiveTimeoutMs);
        writer.WriteString("timeout_code", ToLowerString(node.EffectiveTimeoutCode));

        writer.WriteStartObject("retry");
        var retryMaxAttempts = node.RetryMaxAttempts;
        writer.WriteBoolean("enabled", retryMaxAttempts > 1);
        writer.WriteNumber("max_attempts", retryMaxAttempts);

        writer.WriteStartArray("on");
        var retryOn = node.RetryOn;
        if ((retryOn & RetryOn.Timeout) != 0)
        {
            writer.WriteStringValue("timeout");
        }
        if ((retryOn & RetryOn.Rejected) != 0)
        {
            writer.WriteStringValue("rejected");
        }
        if ((retryOn & RetryOn.Fail) != 0)
        {
            writer.WriteStringValue("fail");
        }
        writer.WriteEndArray();

        writer.WriteEndObject();

        writer.WriteStartObject("hedge");
        var hedgeMaxHedges = node.HedgeMaxHedges;
        writer.WriteBoolean("enabled", hedgeMaxHedges > 0);
        writer.WriteNumber("delay_ms", node.HedgeDelayMs);
        writer.WriteNumber("max_hedges", hedgeMaxHedges);
        writer.WriteEndObject();

        writer.WriteStartObject("shadow");
        writer.WriteBoolean("enabled", node.ShadowPolicyEnabled);
        writer.WriteNumber("sample_rate", node.ShadowSampleRate);
        writer.WriteNumber("timeout_ms", node.ShadowTimeoutMs);
        writer.WriteNumber("cap_ms", node.ShadowCapMs);
        writer.WriteString("join", ToLowerString(node.ShadowJoin));
        writer.WriteBoolean("deterministic", node.ShadowDeterministic);
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    private static void WriteGate(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject("gate");
        writer.WriteString("decision", ToLowerString(node.GateDecision));
        writer.WriteString("reason", ToLowerString(node.GateReason));
        writer.WriteEndObject();
    }

    private static void WriteMemo(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject("memo");
        writer.WriteString("decision", ToLowerString(node.MemoDecision));
        writer.WriteString("reason", ToLowerString(node.MemoReason));
        writer.WriteEndObject();
    }

    private static void WriteBulkhead(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject("bulkhead");
        writer.WriteString("decision", ToLowerString(node.BulkheadDecision));
        writer.WriteString("reason", ToLowerString(node.BulkheadReason));
        writer.WriteEndObject();
    }

    private static void WriteShadow(Utf8JsonWriter writer, in ExecExplainNode node)
    {
        writer.WriteStartObject("shadow");
        writer.WriteString("decision", ToLowerString(node.ShadowDecision));
        writer.WriteString("reason", ToLowerString(node.ShadowReason));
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

    private static string ToLowerString(ShadowJoinMode join)
        => join switch
        {
            ShadowJoinMode.FlowEnd => "flow_end",
            ShadowJoinMode.StepEnd => "step_end",
            _ => join.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainTimeoutCode code)
        => code switch
        {
            ExecExplainTimeoutCode.Timeout => "timeout",
            ExecExplainTimeoutCode.DeadlineTimeout => "deadline_timeout",
            ExecExplainTimeoutCode.Unset => "unset",
            _ => code.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainGateDecision decision)
        => decision switch
        {
            ExecExplainGateDecision.In => "in",
            ExecExplainGateDecision.Out => "out",
            _ => decision.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainGateReason reason)
        => reason switch
        {
            ExecExplainGateReason.NotEnabled => "not_enabled",
            ExecExplainGateReason.AttrsMismatch => "attrs_mismatch",
            ExecExplainGateReason.AttrsMatch => "attrs_match",
            ExecExplainGateReason.RolloutPercent0 => "rollout_percent_0",
            ExecExplainGateReason.RolloutPercent100 => "rollout_percent_100",
            ExecExplainGateReason.RolloutSubjectMissing => "rollout_subject_missing",
            ExecExplainGateReason.RolloutIn => "rollout_in",
            ExecExplainGateReason.RolloutOut => "rollout_out",
            _ => reason.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainMemoDecision decision)
        => decision switch
        {
            ExecExplainMemoDecision.Hit => "hit",
            ExecExplainMemoDecision.Miss => "miss",
            _ => decision.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainMemoReason reason)
        => reason switch
        {
            ExecExplainMemoReason.NotEnabled => "not_enabled",
            ExecExplainMemoReason.CompletedHit => "completed_hit",
            ExecExplainMemoReason.CompletedStore => "completed_store",
            ExecExplainMemoReason.SingleflightFollower => "singleflight_follower",
            ExecExplainMemoReason.SingleflightLeader => "singleflight_leader",
            _ => reason.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainBulkheadDecision decision)
        => decision switch
        {
            ExecExplainBulkheadDecision.Accepted => "accepted",
            ExecExplainBulkheadDecision.Rejected => "rejected",
            _ => decision.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainBulkheadReason reason)
        => reason switch
        {
            ExecExplainBulkheadReason.NotEnabled => "not_enabled",
            ExecExplainBulkheadReason.SlotAcquired => "slot_acquired",
            ExecExplainBulkheadReason.SlotRejected => "slot_rejected",
            ExecExplainBulkheadReason.LimitAcquired => "limit_acquired",
            ExecExplainBulkheadReason.LimitRejected => "limit_rejected",
            _ => reason.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainShadowDecision decision)
        => decision switch
        {
            ExecExplainShadowDecision.Sampled => "sampled",
            ExecExplainShadowDecision.NotSampled => "not_sampled",
            _ => decision.ToString().ToLowerInvariant(),
        };

    private static string ToLowerString(ExecExplainShadowReason reason)
        => reason switch
        {
            ExecExplainShadowReason.NotEnabled => "not_enabled",
            ExecExplainShadowReason.SampleRate0 => "sample_rate_0",
            ExecExplainShadowReason.SampleRate100 => "sample_rate_100",
            ExecExplainShadowReason.MissingSubject => "missing_subject",
            ExecExplainShadowReason.DeterministicIn => "deterministic_in",
            ExecExplainShadowReason.DeterministicOut => "deterministic_out",
            ExecExplainShadowReason.Random => "random",
            _ => reason.ToString().ToLowerInvariant(),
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
