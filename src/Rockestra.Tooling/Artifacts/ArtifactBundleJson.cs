using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rockestra.Tooling;

public static class ArtifactBundleJson
{
    public static string Normalize(string json) => SerializeCanonical(Parse(json));

    public static string ComputeCanonicalSha256Hex(ArtifactBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        var buffer = new ArrayBufferWriter<byte>(32 * 1024);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
        });

        WriteBundle(writer, bundle);
        writer.Flush();

        var hash = SHA256.HashData(buffer.WrittenSpan);
        return Convert.ToHexString(hash);
    }

    public static string ComputeCanonicalSha256Hex(ArtifactOverlay overlay)
    {
        ArgumentNullException.ThrowIfNull(overlay);

        var buffer = new ArrayBufferWriter<byte>(8 * 1024);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
        });

        WriteOverlay(writer, overlay);
        writer.Flush();

        var hash = SHA256.HashData(buffer.WrittenSpan);
        return Convert.ToHexString(hash);
    }

    public static string SerializeCanonical(ArtifactBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        var buffer = new ArrayBufferWriter<byte>(32 * 1024);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
        });

        WriteBundle(writer, bundle);
        writer.Flush();

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static ArtifactBundle Parse(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Artifact bundle root must be a JSON object.");
        }

        var unknownFields = new List<ArtifactUnknownField>();
        TrackUnknownBundleFields(root, unknownFields);

        var baseArtifact = root.TryGetProperty("base", out var baseElement)
            ? ParseBase(baseElement, "$.base", unknownFields)
            : null;

        var overlays = root.TryGetProperty("overlays", out var overlaysElement)
            ? ParseOverlays(overlaysElement, "$.overlays", unknownFields)
            : null;

        return new ArtifactBundle(baseArtifact, overlays)
        {
            UnknownFields = unknownFields.Count == 0 ? Array.Empty<ArtifactUnknownField>() : unknownFields,
        };
    }

    private static void TrackUnknownBundleFields(JsonElement element, List<ArtifactUnknownField> unknownFields)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "base" or "overlays")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"$.{prop.Name}", prop.Name));
        }
    }

    private static void WriteBundle(Utf8JsonWriter writer, ArtifactBundle bundle)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("base");
        if (bundle.Base is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            WriteBase(writer, bundle.Base);
        }

        writer.WritePropertyName("overlays");
        if (bundle.Overlays is null)
        {
            writer.WriteStartArray();
            writer.WriteEndArray();
        }
        else
        {
            WriteOverlays(writer, bundle.Overlays);
        }

        writer.WriteEndObject();
    }

    private static void WriteBase(Utf8JsonWriter writer, ArtifactBase baseArtifact)
    {
        writer.WriteStartObject();

        if (baseArtifact.FormatVersion is not null)
        {
            writer.WriteNumber("format_version", baseArtifact.FormatVersion.Value);
        }

        if (!string.IsNullOrEmpty(baseArtifact.ArtifactId))
        {
            writer.WriteString("artifact_id", baseArtifact.ArtifactId);
        }

        if (baseArtifact.Flows is not null)
        {
            writer.WritePropertyName("flows");
            WriteStringKeyedObject(writer, baseArtifact.Flows, static (w, flow) => WriteFlow(w, flow));
        }

        writer.WriteEndObject();
    }

    private static void WriteFlow(Utf8JsonWriter writer, ArtifactFlow flow)
    {
        writer.WriteStartObject();

        if (flow.DefaultTimeoutMs is not null)
        {
            writer.WriteNumber("default_timeout_ms", flow.DefaultTimeoutMs.Value);
        }

        if (flow.Slots is not null)
        {
            writer.WritePropertyName("slots");
            WriteStringKeyedObject(writer, flow.Slots, static (w, slot) => WriteSlot(w, slot));
        }

        writer.WriteEndObject();
    }

    private static void WriteSlot(Utf8JsonWriter writer, ArtifactSlot slot)
    {
        writer.WriteStartObject();

        if (slot.MaxConcurrency is not null)
        {
            writer.WriteNumber("max_concurrency", slot.MaxConcurrency.Value);
        }

        if (slot.DefaultTimeoutMs is not null)
        {
            writer.WriteNumber("default_timeout_ms", slot.DefaultTimeoutMs.Value);
        }

        if (slot.Calls is not null)
        {
            writer.WritePropertyName("calls");
            writer.WriteStartArray();
            foreach (var call in slot.Calls)
            {
                WriteCall(writer, call);
            }
            writer.WriteEndArray();
        }

        if (slot.Steps is not null)
        {
            writer.WritePropertyName("steps");
            writer.WriteStartArray();
            foreach (var step in slot.Steps)
            {
                WriteStep(writer, step);
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteCall(Utf8JsonWriter writer, ArtifactCall call)
    {
        writer.WriteStartObject();

        if (!string.IsNullOrEmpty(call.CallId))
        {
            writer.WriteString("call_id", call.CallId);
        }

        if (!string.IsNullOrEmpty(call.Use))
        {
            writer.WriteString("use", call.Use);
        }

        if (call.Enabled is not null)
        {
            writer.WriteBoolean("enabled", call.Enabled.Value);
        }

        if (call.Args is not null)
        {
            writer.WritePropertyName("args");
            WriteCanonicalJsonElement(writer, call.Args.Value);
        }

        if (call.Policies is not null)
        {
            writer.WritePropertyName("policies");
            WriteCanonicalJsonElement(writer, call.Policies.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteStep(Utf8JsonWriter writer, ArtifactStep step)
    {
        writer.WriteStartObject();

        if (!string.IsNullOrEmpty(step.StepId))
        {
            writer.WriteString("step_id", step.StepId);
        }

        if (!string.IsNullOrEmpty(step.Use))
        {
            writer.WriteString("use", step.Use);
        }

        if (step.Enabled is not null)
        {
            writer.WriteBoolean("enabled", step.Enabled.Value);
        }

        if (step.Args is not null)
        {
            writer.WritePropertyName("args");
            WriteCanonicalJsonElement(writer, step.Args.Value);
        }

        if (step.Policies is not null)
        {
            writer.WritePropertyName("policies");
            WriteCanonicalJsonElement(writer, step.Policies.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteOverlays(Utf8JsonWriter writer, IReadOnlyList<ArtifactOverlay> overlays)
    {
        writer.WriteStartArray();
        foreach (var overlay in overlays
            .OrderBy(static x => GetLayerOrder(x.Layer))
            .ThenBy(static x => x.Priority ?? 0)
            .ThenBy(static x => x.OverlayId ?? string.Empty, StringComparer.Ordinal))
        {
            WriteOverlay(writer, overlay);
        }
        writer.WriteEndArray();
    }

    private static void WriteOverlay(Utf8JsonWriter writer, ArtifactOverlay overlay)
    {
        writer.WriteStartObject();

        if (!string.IsNullOrEmpty(overlay.Layer))
        {
            writer.WriteString("layer", overlay.Layer);
        }

        if (!string.IsNullOrEmpty(overlay.OverlayId))
        {
            writer.WriteString("overlay_id", overlay.OverlayId);
        }

        if (overlay.Selector is not null)
        {
            writer.WritePropertyName("selector");
            WriteCanonicalJsonElement(writer, overlay.Selector.Value);
        }

        if (overlay.Priority is not null)
        {
            writer.WriteNumber("priority", overlay.Priority.Value);
        }

        if (overlay.TtlSeconds is not null)
        {
            writer.WriteNumber("ttl_seconds", overlay.TtlSeconds.Value);
        }

        if (!string.IsNullOrEmpty(overlay.Operator))
        {
            writer.WriteString("operator", overlay.Operator);
        }

        if (!string.IsNullOrEmpty(overlay.Reason))
        {
            writer.WriteString("reason", overlay.Reason);
        }

        if (overlay.Flows is not null)
        {
            writer.WritePropertyName("flows");
            WriteStringKeyedObject(writer, overlay.Flows, static (w, flow) => WriteOverlayFlow(w, flow));
        }

        writer.WriteEndObject();
    }

    private static void WriteOverlayFlow(Utf8JsonWriter writer, ArtifactOverlayFlow flow)
    {
        writer.WriteStartObject();

        if (flow.Slots is not null)
        {
            writer.WritePropertyName("slots");
            WriteStringKeyedObject(writer, flow.Slots, static (w, slot) => WriteOverlaySlot(w, slot));
        }

        writer.WriteEndObject();
    }

    private static void WriteOverlaySlot(Utf8JsonWriter writer, ArtifactOverlaySlot slot)
    {
        writer.WriteStartObject();

        if (slot.MaxConcurrency is not null)
        {
            writer.WriteNumber("max_concurrency", slot.MaxConcurrency.Value);
        }

        if (slot.DefaultTimeoutMs is not null)
        {
            writer.WriteNumber("default_timeout_ms", slot.DefaultTimeoutMs.Value);
        }

        if (slot.CallOverrides is not null)
        {
            writer.WritePropertyName("call_overrides");
            WriteStringKeyedObject(writer, slot.CallOverrides, static (w, call) => WriteCallOverride(w, call));
        }

        if (slot.StepOverrides is not null)
        {
            writer.WritePropertyName("step_overrides");
            WriteStringKeyedObject(writer, slot.StepOverrides, static (w, step) => WriteStepOverride(w, step));
        }

        writer.WriteEndObject();
    }

    private static void WriteCallOverride(Utf8JsonWriter writer, ArtifactCallOverride call)
    {
        writer.WriteStartObject();

        if (!string.IsNullOrEmpty(call.Use))
        {
            writer.WriteString("use", call.Use);
        }

        if (call.Enabled is not null)
        {
            writer.WriteBoolean("enabled", call.Enabled.Value);
        }

        if (call.Args is not null)
        {
            writer.WritePropertyName("args");
            WriteCanonicalJsonElement(writer, call.Args.Value);
        }

        if (call.Policies is not null)
        {
            writer.WritePropertyName("policies");
            WriteCanonicalJsonElement(writer, call.Policies.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteStepOverride(Utf8JsonWriter writer, ArtifactStepOverride step)
    {
        writer.WriteStartObject();

        if (!string.IsNullOrEmpty(step.Use))
        {
            writer.WriteString("use", step.Use);
        }

        if (step.Enabled is not null)
        {
            writer.WriteBoolean("enabled", step.Enabled.Value);
        }

        if (step.Args is not null)
        {
            writer.WritePropertyName("args");
            WriteCanonicalJsonElement(writer, step.Args.Value);
        }

        if (step.Policies is not null)
        {
            writer.WritePropertyName("policies");
            WriteCanonicalJsonElement(writer, step.Policies.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteStringKeyedObject<TValue>(
        Utf8JsonWriter writer,
        IReadOnlyDictionary<string, TValue> values,
        Action<Utf8JsonWriter, TValue> writeValue)
    {
        writer.WriteStartObject();

        var keys = values.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);

        foreach (var key in keys)
        {
            writer.WritePropertyName(key);
            writeValue(writer, values[key]);
        }

        writer.WriteEndObject();
    }

    private static void WriteCanonicalJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                var properties = element.EnumerateObject().ToArray();
                Array.Sort(properties, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));

                foreach (var prop in properties)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalJsonElement(writer, prop.Value);
                }

                writer.WriteEndObject();
                return;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJsonElement(writer, item);
                }
                writer.WriteEndArray();
                return;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                return;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var i64))
                {
                    writer.WriteNumberValue(i64);
                    return;
                }

                if (element.TryGetDecimal(out var dec))
                {
                    writer.WriteNumberValue(dec);
                    return;
                }

                writer.WriteRawValue(element.GetRawText());
                return;
            case JsonValueKind.True:
            case JsonValueKind.False:
                writer.WriteBooleanValue(element.GetBoolean());
                return;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(element), $"Unsupported JSON token: {element.ValueKind}");
        }
    }

    private static int GetLayerOrder(string? layer)
    {
        if (string.Equals(layer, "base", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(layer, "environment", StringComparison.OrdinalIgnoreCase))
        {
            return 10;
        }

        if (string.Equals(layer, "experiment", StringComparison.OrdinalIgnoreCase))
        {
            return 20;
        }

        if (string.Equals(layer, "qos", StringComparison.OrdinalIgnoreCase))
        {
            return 30;
        }

        if (string.Equals(layer, "emergency", StringComparison.OrdinalIgnoreCase))
        {
            return 40;
        }

        return 100;
    }

    private static ArtifactBase? ParseBase(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'base' must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "format_version" or "artifact_id" or "flows")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var formatVersion = TryGetInt32(element, "format_version");
        var artifactId = TryGetString(element, "artifact_id");
        var flows = element.TryGetProperty("flows", out var flowsElement)
            ? ParseFlows(flowsElement, $"{path}.flows", unknownFields)
            : null;

        return new ArtifactBase(formatVersion, artifactId, flows);
    }

    private static IReadOnlyDictionary<string, ArtifactFlow>? ParseFlows(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'flows' must be a JSON object.");
        }

        var flows = new Dictionary<string, ArtifactFlow>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            flows[prop.Name] = ParseFlow(prop.Value, $"{path}.{prop.Name}", unknownFields) ?? new ArtifactFlow(null, null);
        }

        return flows;
    }

    private static ArtifactFlow? ParseFlow(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Flow must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "default_timeout_ms" or "slots")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var defaultTimeoutMs = TryGetInt32(element, "default_timeout_ms");

        var slots = element.TryGetProperty("slots", out var slotsElement)
            ? ParseSlots(slotsElement, $"{path}.slots", unknownFields)
            : null;

        return new ArtifactFlow(defaultTimeoutMs, slots);
    }

    private static IReadOnlyDictionary<string, ArtifactSlot>? ParseSlots(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'slots' must be a JSON object.");
        }

        var slots = new Dictionary<string, ArtifactSlot>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            slots[prop.Name] = ParseSlot(prop.Value, $"{path}.{prop.Name}", unknownFields) ?? new ArtifactSlot(null, null, null, null);
        }

        return slots;
    }

    private static ArtifactSlot? ParseSlot(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Slot must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "max_concurrency" or "default_timeout_ms" or "calls" or "steps")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var maxConcurrency = TryGetInt32(element, "max_concurrency");
        var defaultTimeoutMs = TryGetInt32(element, "default_timeout_ms");

        var calls = element.TryGetProperty("calls", out var callsElement)
            ? ParseCalls(callsElement, $"{path}.calls", unknownFields)
            : null;

        var steps = element.TryGetProperty("steps", out var stepsElement)
            ? ParseSteps(stepsElement, $"{path}.steps", unknownFields)
            : null;

        return new ArtifactSlot(maxConcurrency, defaultTimeoutMs, calls, steps);
    }

    private static IReadOnlyList<ArtifactCall>? ParseCalls(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("'calls' must be a JSON array.");
        }

        var calls = new List<ArtifactCall>();
        var i = 0;
        foreach (var item in element.EnumerateArray())
        {
            calls.Add(ParseCall(item, $"{path}[{i}]", unknownFields) ?? new ArtifactCall(null, null, null, null, null));
            i++;
        }

        return calls;
    }

    private static ArtifactCall? ParseCall(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Call must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "call_id" or "use" or "enabled" or "args" or "policies")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var callId = TryGetString(element, "call_id");
        var use = TryGetString(element, "use");
        var enabled = TryGetBoolean(element, "enabled");
        var args = TryGetElementClone(element, "args");
        var policies = TryGetElementClone(element, "policies");

        return new ArtifactCall(callId, use, enabled, args, policies);
    }

    private static IReadOnlyList<ArtifactStep>? ParseSteps(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("'steps' must be a JSON array.");
        }

        var steps = new List<ArtifactStep>();
        var i = 0;
        foreach (var item in element.EnumerateArray())
        {
            steps.Add(ParseStep(item, $"{path}[{i}]", unknownFields) ?? new ArtifactStep(null, null, null, null, null));
            i++;
        }

        return steps;
    }

    private static ArtifactStep? ParseStep(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Step must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "step_id" or "use" or "enabled" or "args" or "policies")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var stepId = TryGetString(element, "step_id");
        var use = TryGetString(element, "use");
        var enabled = TryGetBoolean(element, "enabled");
        var args = TryGetElementClone(element, "args");
        var policies = TryGetElementClone(element, "policies");

        return new ArtifactStep(stepId, use, enabled, args, policies);
    }

    private static IReadOnlyList<ArtifactOverlay>? ParseOverlays(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("'overlays' must be a JSON array.");
        }

        var parsed = new List<OverlayWithOriginalIndex>();
        var i = 0;
        foreach (var item in element.EnumerateArray())
        {
            parsed.Add(new OverlayWithOriginalIndex(
                Overlay: ParseOverlay(item, $"{path}[{i}]", unknownFields) ?? new ArtifactOverlay(null, null, null, null, null, null, null, null),
                OriginalIndex: i));
            i++;
        }

        if (parsed.Count <= 1)
        {
            return parsed.Count == 0 ? Array.Empty<ArtifactOverlay>() : [parsed[0].Overlay];
        }

        parsed.Sort(static (a, b) =>
        {
            var c = GetLayerOrder(a.Overlay.Layer).CompareTo(GetLayerOrder(b.Overlay.Layer));
            if (c != 0)
            {
                return c;
            }

            c = (a.Overlay.Priority ?? 0).CompareTo(b.Overlay.Priority ?? 0);
            if (c != 0)
            {
                return c;
            }

            c = StringComparer.Ordinal.Compare(a.Overlay.OverlayId ?? string.Empty, b.Overlay.OverlayId ?? string.Empty);
            if (c != 0)
            {
                return c;
            }

            // Ensure deterministic ordering for duplicates (equivalent to stable sort).
            return a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        var newIndexByOriginalIndex = new int[parsed.Count];
        var overlays = new List<ArtifactOverlay>(parsed.Count);

        for (var newIndex = 0; newIndex < parsed.Count; newIndex++)
        {
            overlays.Add(parsed[newIndex].Overlay);
            newIndexByOriginalIndex[parsed[newIndex].OriginalIndex] = newIndex;
        }

        RewriteUnknownOverlayArrayIndices(path, newIndexByOriginalIndex, unknownFields);

        return overlays;
    }

    private readonly record struct OverlayWithOriginalIndex(ArtifactOverlay Overlay, int OriginalIndex);

    private static void RewriteUnknownOverlayArrayIndices(
        string overlaysPath,
        IReadOnlyList<int> newIndexByOriginalIndex,
        List<ArtifactUnknownField> unknownFields)
    {
        var prefix = overlaysPath + "[";

        for (var i = 0; i < unknownFields.Count; i++)
        {
            var field = unknownFields[i];

            if (!field.Path.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var indexStart = prefix.Length;
            var indexEnd = field.Path.IndexOf(']', indexStart);
            if (indexEnd < 0)
            {
                continue;
            }

            if (!int.TryParse(
                    field.Path.AsSpan(indexStart, indexEnd - indexStart),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var originalIndex))
            {
                continue;
            }

            if ((uint)originalIndex >= (uint)newIndexByOriginalIndex.Count)
            {
                continue;
            }

            var newIndex = newIndexByOriginalIndex[originalIndex];
            if (newIndex == originalIndex)
            {
                continue;
            }

            var suffix = field.Path[(indexEnd + 1)..];
            unknownFields[i] = new ArtifactUnknownField(
                Path: $"{overlaysPath}[{newIndex.ToString(CultureInfo.InvariantCulture)}]{suffix}",
                Name: field.Name);
        }
    }

    private static ArtifactOverlay? ParseOverlay(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Overlay must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "layer" or "overlay_id" or "selector" or "priority" or "ttl_seconds" or "operator" or "reason" or "flows")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var layer = TryGetString(element, "layer");
        var overlayId = TryGetString(element, "overlay_id");
        var selector = TryGetElementClone(element, "selector");
        var priority = TryGetInt32(element, "priority");
        var ttlSeconds = TryGetInt32(element, "ttl_seconds");
        var operatorName = TryGetString(element, "operator");
        var reason = TryGetString(element, "reason");
        var flows = element.TryGetProperty("flows", out var flowsElement)
            ? ParseOverlayFlows(flowsElement, $"{path}.flows", unknownFields)
            : null;

        return new ArtifactOverlay(layer, overlayId, selector, priority, ttlSeconds, operatorName, reason, flows);
    }

    private static IReadOnlyDictionary<string, ArtifactOverlayFlow>? ParseOverlayFlows(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'flows' must be a JSON object.");
        }

        var flows = new Dictionary<string, ArtifactOverlayFlow>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            flows[prop.Name] = ParseOverlayFlow(prop.Value, $"{path}.{prop.Name}", unknownFields) ?? new ArtifactOverlayFlow(null);
        }

        return flows;
    }

    private static ArtifactOverlayFlow? ParseOverlayFlow(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Overlay flow must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "slots")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var slots = element.TryGetProperty("slots", out var slotsElement)
            ? ParseOverlaySlots(slotsElement, $"{path}.slots", unknownFields)
            : null;

        return new ArtifactOverlayFlow(slots);
    }

    private static IReadOnlyDictionary<string, ArtifactOverlaySlot>? ParseOverlaySlots(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'slots' must be a JSON object.");
        }

        var slots = new Dictionary<string, ArtifactOverlaySlot>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            slots[prop.Name] = ParseOverlaySlot(prop.Value, $"{path}.{prop.Name}", unknownFields) ?? new ArtifactOverlaySlot(null, null, null, null);
        }

        return slots;
    }

    private static ArtifactOverlaySlot? ParseOverlaySlot(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Overlay slot must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "max_concurrency" or "default_timeout_ms" or "call_overrides" or "step_overrides")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var maxConcurrency = TryGetInt32(element, "max_concurrency");
        var defaultTimeoutMs = TryGetInt32(element, "default_timeout_ms");
        var callOverrides = element.TryGetProperty("call_overrides", out var callOverridesElement)
            ? ParseCallOverrides(callOverridesElement, $"{path}.call_overrides", unknownFields)
            : null;
        var stepOverrides = element.TryGetProperty("step_overrides", out var stepOverridesElement)
            ? ParseStepOverrides(stepOverridesElement, $"{path}.step_overrides", unknownFields)
            : null;

        return new ArtifactOverlaySlot(maxConcurrency, defaultTimeoutMs, callOverrides, stepOverrides);
    }

    private static IReadOnlyDictionary<string, ArtifactCallOverride>? ParseCallOverrides(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'call_overrides' must be a JSON object.");
        }

        var overrides = new Dictionary<string, ArtifactCallOverride>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            overrides[prop.Name] = ParseCallOverride(prop.Value, $"{path}.{prop.Name}", unknownFields) ?? new ArtifactCallOverride(null, null, null, null);
        }

        return overrides;
    }

    private static ArtifactCallOverride? ParseCallOverride(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Call override must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "use" or "enabled" or "args" or "policies")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var use = TryGetString(element, "use");
        var enabled = TryGetBoolean(element, "enabled");
        var args = TryGetElementClone(element, "args");
        var policies = TryGetElementClone(element, "policies");

        return new ArtifactCallOverride(use, enabled, args, policies);
    }

    private static IReadOnlyDictionary<string, ArtifactStepOverride>? ParseStepOverrides(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("'step_overrides' must be a JSON object.");
        }

        var overrides = new Dictionary<string, ArtifactStepOverride>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            overrides[prop.Name] = ParseStepOverride(prop.Value, $"{path}.{prop.Name}", unknownFields) ?? new ArtifactStepOverride(null, null, null, null);
        }

        return overrides;
    }

    private static ArtifactStepOverride? ParseStepOverride(JsonElement element, string path, List<ArtifactUnknownField> unknownFields)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Step override must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "use" or "enabled" or "args" or "policies")
            {
                continue;
            }

            unknownFields.Add(new ArtifactUnknownField($"{path}.{prop.Name}", prop.Name));
        }

        var use = TryGetString(element, "use");
        var enabled = TryGetBoolean(element, "enabled");
        var args = TryGetElementClone(element, "args");
        var policies = TryGetElementClone(element, "policies");

        return new ArtifactStepOverride(use, enabled, args, policies);
    }

    private static string? TryGetString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? TryGetInt32(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)
            ? value
            : null;

    private static bool? TryGetBoolean(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ? prop.GetBoolean()
            : null;

    private static JsonElement? TryGetElementClone(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return prop.Clone();
    }
}
