using System.Text.Json;
using Rockestra.Core;

namespace Rockestra.Tooling;

public sealed record OverlaySelectorInput(
    string? Env,
    IReadOnlyDictionary<string, string>? Variants,
    IReadOnlyDictionary<string, string>? Attrs);

internal readonly record struct OverlaySelectorDefinition(
    string? Env,
    string? ExperimentLayer,
    string? Variant,
    string? QosTier,
    IReadOnlyDictionary<string, string>? Attrs,
    GateRollout Rollout)
{
    public bool IsEmpty
        => Env is null &&
           ExperimentLayer is null &&
           Variant is null &&
           QosTier is null &&
           Attrs is null &&
           !Rollout.IsEnabled;
}

internal static class OverlaySelectorSchema
{
    public static bool TryParse(
        JsonElement selector,
        string selectorPath,
        string diagnosticCode,
        Action<string, string, string> addDiagnostic,
        out OverlaySelectorDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(addDiagnostic);

        if (selector.ValueKind != JsonValueKind.Object)
        {
            addDiagnostic(selectorPath, diagnosticCode, "'overlay.selector' must be a JSON object.");
            definition = default;
            return false;
        }

        List<string>? unknownFields = null;

        foreach (var prop in selector.EnumerateObject())
        {
            if (prop.Name is "env" or "experiment_layer" or "variant" or "qos_tier" or "attrs" or "rollout")
            {
                continue;
            }

            unknownFields ??= new List<string>();
            unknownFields.Add(prop.Name);
        }

        if (unknownFields is not null)
        {
            unknownFields.Sort(StringComparer.Ordinal);
            for (var i = 0; i < unknownFields.Count; i++)
            {
                var field = unknownFields[i];
                addDiagnostic($"{selectorPath}.{field}", diagnosticCode, $"Unknown selector field '{field}'.");
            }

            definition = default;
            return false;
        }

        string? env = null;
        if (selector.TryGetProperty("env", out var envElement) && envElement.ValueKind != JsonValueKind.Null)
        {
            if (envElement.ValueKind != JsonValueKind.String)
            {
                addDiagnostic($"{selectorPath}.env", diagnosticCode, "'selector.env' must be a string.");
                definition = default;
                return false;
            }

            env = envElement.GetString();
            if (string.IsNullOrEmpty(env))
            {
                addDiagnostic($"{selectorPath}.env", diagnosticCode, "'selector.env' must be a non-empty string.");
                definition = default;
                return false;
            }
        }

        string? experimentLayer = null;
        if (selector.TryGetProperty("experiment_layer", out var experimentLayerElement) && experimentLayerElement.ValueKind != JsonValueKind.Null)
        {
            if (experimentLayerElement.ValueKind != JsonValueKind.String)
            {
                addDiagnostic($"{selectorPath}.experiment_layer", diagnosticCode, "'selector.experiment_layer' must be a string.");
                definition = default;
                return false;
            }

            experimentLayer = experimentLayerElement.GetString();
            if (string.IsNullOrEmpty(experimentLayer))
            {
                addDiagnostic($"{selectorPath}.experiment_layer", diagnosticCode, "'selector.experiment_layer' must be a non-empty string.");
                definition = default;
                return false;
            }
        }

        string? variant = null;
        if (selector.TryGetProperty("variant", out var variantElement) && variantElement.ValueKind != JsonValueKind.Null)
        {
            if (variantElement.ValueKind != JsonValueKind.String)
            {
                addDiagnostic($"{selectorPath}.variant", diagnosticCode, "'selector.variant' must be a string.");
                definition = default;
                return false;
            }

            variant = variantElement.GetString();
            if (string.IsNullOrEmpty(variant))
            {
                addDiagnostic($"{selectorPath}.variant", diagnosticCode, "'selector.variant' must be a non-empty string.");
                definition = default;
                return false;
            }
        }

        if ((experimentLayer is null) != (variant is null))
        {
            if (experimentLayer is null)
            {
                addDiagnostic(
                    $"{selectorPath}.experiment_layer",
                    diagnosticCode,
                    "'selector.experiment_layer' is required when 'selector.variant' is set.");
            }
            else
            {
                addDiagnostic(
                    $"{selectorPath}.variant",
                    diagnosticCode,
                    "'selector.variant' is required when 'selector.experiment_layer' is set.");
            }

            definition = default;
            return false;
        }

        string? qosTier = null;
        if (selector.TryGetProperty("qos_tier", out var qosTierElement) && qosTierElement.ValueKind != JsonValueKind.Null)
        {
            if (qosTierElement.ValueKind != JsonValueKind.String)
            {
                addDiagnostic($"{selectorPath}.qos_tier", diagnosticCode, "'selector.qos_tier' must be a string.");
                definition = default;
                return false;
            }

            qosTier = qosTierElement.GetString();
            if (string.IsNullOrEmpty(qosTier))
            {
                addDiagnostic($"{selectorPath}.qos_tier", diagnosticCode, "'selector.qos_tier' must be a non-empty string.");
                definition = default;
                return false;
            }
        }

        Dictionary<string, string>? attrs = null;
        if (selector.TryGetProperty("attrs", out var attrsElement) && attrsElement.ValueKind != JsonValueKind.Null)
        {
            if (attrsElement.ValueKind != JsonValueKind.Object)
            {
                addDiagnostic($"{selectorPath}.attrs", diagnosticCode, "'selector.attrs' must be a JSON object.");
                definition = default;
                return false;
            }

            foreach (var attr in attrsElement.EnumerateObject())
            {
                if (attr.Value.ValueKind != JsonValueKind.String)
                {
                    addDiagnostic($"{selectorPath}.attrs.{attr.Name}", diagnosticCode, "'selector.attrs' values must be strings.");
                    definition = default;
                    return false;
                }

                var value = attr.Value.GetString();
                if (string.IsNullOrEmpty(value))
                {
                    addDiagnostic($"{selectorPath}.attrs.{attr.Name}", diagnosticCode, "'selector.attrs' values must be non-empty strings.");
                    definition = default;
                    return false;
                }

                attrs ??= new Dictionary<string, string>(StringComparer.Ordinal);
                attrs[attr.Name] = value;
            }
        }

        var rollout = GateRollout.Unset;
        if (selector.TryGetProperty("rollout", out var rolloutElement) && rolloutElement.ValueKind != JsonValueKind.Null)
        {
            if (!TryParseRollout(rolloutElement, $"{selectorPath}.rollout", diagnosticCode, addDiagnostic, out rollout))
            {
                definition = default;
                return false;
            }
        }

        definition = new OverlaySelectorDefinition(
            Env: env,
            ExperimentLayer: experimentLayer,
            Variant: variant,
            QosTier: qosTier,
            Attrs: attrs,
            Rollout: rollout);

        if (definition.IsEmpty)
        {
            addDiagnostic(selectorPath, diagnosticCode, "'overlay.selector' must not be empty.");
            definition = default;
            return false;
        }

        return true;
    }

    private static bool TryParseRollout(
        JsonElement element,
        string rolloutPath,
        string diagnosticCode,
        Action<string, string, string> addDiagnostic,
        out GateRollout rollout)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            addDiagnostic(rolloutPath, diagnosticCode, "'selector.rollout' must be a JSON object.");
            rollout = GateRollout.Unset;
            return false;
        }

        List<string>? unknownFields = null;

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "percent" or "hash_attr" or "salt")
            {
                continue;
            }

            unknownFields ??= new List<string>();
            unknownFields.Add(prop.Name);
        }

        if (unknownFields is not null)
        {
            unknownFields.Sort(StringComparer.Ordinal);
            for (var i = 0; i < unknownFields.Count; i++)
            {
                var field = unknownFields[i];
                addDiagnostic($"{rolloutPath}.{field}", diagnosticCode, $"Unknown selector.rollout field '{field}'.");
            }

            rollout = GateRollout.Unset;
            return false;
        }

        int? percent = null;
        if (element.TryGetProperty("percent", out var percentElement) && percentElement.ValueKind != JsonValueKind.Null)
        {
            if (percentElement.ValueKind != JsonValueKind.Number || !percentElement.TryGetInt32(out var parsed))
            {
                addDiagnostic($"{rolloutPath}.percent", diagnosticCode, "'selector.rollout.percent' must be an integer in [0,100].");
                rollout = GateRollout.Unset;
                return false;
            }

            if (parsed < 0 || parsed > 100)
            {
                addDiagnostic($"{rolloutPath}.percent", diagnosticCode, "'selector.rollout.percent' must be in [0,100].");
                rollout = GateRollout.Unset;
                return false;
            }

            percent = parsed;
        }

        string? hashAttr = null;
        if (element.TryGetProperty("hash_attr", out var hashAttrElement) && hashAttrElement.ValueKind != JsonValueKind.Null)
        {
            if (hashAttrElement.ValueKind != JsonValueKind.String)
            {
                addDiagnostic($"{rolloutPath}.hash_attr", diagnosticCode, "'selector.rollout.hash_attr' must be a string.");
                rollout = GateRollout.Unset;
                return false;
            }

            hashAttr = hashAttrElement.GetString();
            if (string.IsNullOrEmpty(hashAttr))
            {
                addDiagnostic($"{rolloutPath}.hash_attr", diagnosticCode, "'selector.rollout.hash_attr' must be non-empty.");
                rollout = GateRollout.Unset;
                return false;
            }
        }

        string? salt = null;
        if (element.TryGetProperty("salt", out var saltElement) && saltElement.ValueKind != JsonValueKind.Null)
        {
            if (saltElement.ValueKind != JsonValueKind.String)
            {
                addDiagnostic($"{rolloutPath}.salt", diagnosticCode, "'selector.rollout.salt' must be a string.");
                rollout = GateRollout.Unset;
                return false;
            }

            salt = saltElement.GetString();
            if (string.IsNullOrEmpty(salt))
            {
                addDiagnostic($"{rolloutPath}.salt", diagnosticCode, "'selector.rollout.salt' must be non-empty.");
                rollout = GateRollout.Unset;
                return false;
            }
        }

        if (percent is null)
        {
            addDiagnostic($"{rolloutPath}.percent", diagnosticCode, "'selector.rollout.percent' is required when 'selector.rollout' is set.");
            rollout = GateRollout.Unset;
            return false;
        }

        if (hashAttr is null)
        {
            addDiagnostic($"{rolloutPath}.hash_attr", diagnosticCode, "'selector.rollout.hash_attr' is required when 'selector.rollout' is set.");
            rollout = GateRollout.Unset;
            return false;
        }

        if (salt is null)
        {
            addDiagnostic($"{rolloutPath}.salt", diagnosticCode, "'selector.rollout.salt' is required when 'selector.rollout' is set.");
            rollout = GateRollout.Unset;
            return false;
        }

        rollout = new GateRollout(percent.Value, hashAttr, salt);
        return true;
    }
}

internal static class OverlaySelectorEvaluator
{
    internal readonly record struct Decision(bool Matched, string Reason);

    public static Decision Evaluate(in OverlaySelectorDefinition selector, OverlaySelectorInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (selector.Env is not null)
        {
            if (string.IsNullOrEmpty(input.Env) || !string.Equals(input.Env, selector.Env, StringComparison.Ordinal))
            {
                return new Decision(Matched: false, Reason: "env_mismatch");
            }
        }

        if (selector.ExperimentLayer is not null)
        {
            var variants = input.Variants;
            if (variants is null)
            {
                return new Decision(Matched: false, Reason: "variant_mismatch");
            }

            if (!variants.TryGetValue(selector.ExperimentLayer, out var actual) ||
                !string.Equals(actual, selector.Variant, StringComparison.Ordinal))
            {
                return new Decision(Matched: false, Reason: "variant_mismatch");
            }
        }

        if (selector.QosTier is not null)
        {
            var attrs = input.Attrs;
            if (attrs is null ||
                !attrs.TryGetValue("qos_tier", out var actual) ||
                !string.Equals(actual, selector.QosTier, StringComparison.Ordinal))
            {
                return new Decision(Matched: false, Reason: "qos_tier_mismatch");
            }
        }

        if (selector.Attrs is not null)
        {
            var attrs = input.Attrs;
            if (attrs is null)
            {
                return new Decision(Matched: false, Reason: "attrs_missing");
            }

            string? mismatchKey = null;

            foreach (var (key, expected) in selector.Attrs)
            {
                if (!attrs.TryGetValue(key, out var actual) ||
                    !string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    mismatchKey = mismatchKey is null || StringComparer.Ordinal.Compare(key, mismatchKey) < 0
                        ? key
                        : mismatchKey;
                }
            }

            if (mismatchKey is not null)
            {
                return new Decision(Matched: false, Reason: string.Concat("attr_mismatch:", mismatchKey));
            }
        }

        var rollout = selector.Rollout;
        if (rollout.IsEnabled)
        {
            var attrs = input.Attrs;
            if (attrs is null)
            {
                return new Decision(Matched: false, Reason: "rollout_attrs_missing");
            }

            if (!attrs.TryGetValue(rollout.HashAttr, out var subject) || string.IsNullOrEmpty(subject))
            {
                return new Decision(Matched: false, Reason: "rollout_subject_missing");
            }

            var percent = rollout.Percent;

            if (percent <= 0)
            {
                return new Decision(Matched: false, Reason: "rollout_percent_0");
            }

            if (percent < 100)
            {
                var bucket = global::Rockestra.Core.RolloutHash.ComputeBucket100(rollout.Salt, subject);
                if (bucket >= percent)
                {
                    return new Decision(Matched: false, Reason: "rollout_bucket_miss");
                }
            }
        }

        return new Decision(Matched: true, Reason: "matched");
    }

    public static bool IsMatch(in OverlaySelectorDefinition selector, OverlaySelectorInput input)
        => Evaluate(selector, input).Matched;
}
