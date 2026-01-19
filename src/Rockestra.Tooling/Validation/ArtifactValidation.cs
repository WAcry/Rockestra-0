using Rockestra.Core;

namespace Rockestra.Tooling;

public enum ArtifactDiagnosticSeverity
{
    Error = 0,
    Warning = 1,
}

public readonly record struct ArtifactDiagnostic(
    ArtifactDiagnosticSeverity Severity,
    string Code,
    string Message,
    string Path);

public sealed class ArtifactValidationResult
{
    public ArtifactValidationResult(IReadOnlyList<ArtifactDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Diagnostics = diagnostics;
    }

    public IReadOnlyList<ArtifactDiagnostic> Diagnostics { get; }

    public bool HasErrors => Diagnostics.Any(static x => x.Severity == ArtifactDiagnosticSeverity.Error);
}

public static class ArtifactValidator
{
    private const string CodeMissingField = "RK1001";
    private const string CodeUnknownField = "RK1002";
    private const string CodeIllegalSlotShape = "RK1101";
    private const string CodeUnsupportedOverlaySelector = "RK1201";
    private const string CodeUnknownFlowId = "RK2001";
    private const string CodeUnknownSlotId = "RK2002";
    private const string CodeUnknownModuleTypeId = "RK2003";
    private const string CodeIdNotSnakeCase = "RK3001";
    private const string CodeSlotShapeMismatch = "RK2101";

    public static ArtifactValidationResult Validate(
        ArtifactBundle bundle,
        FlowRegistry registry,
        ModuleCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(catalog);

        var diagnostics = new List<ArtifactDiagnostic>();

        ValidateBundle(bundle, registry, catalog, diagnostics);

        return new ArtifactValidationResult(diagnostics);
    }

    private static void ValidateBundle(
        ArtifactBundle bundle,
        FlowRegistry registry,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        ValidateUnknownFields(bundle, diagnostics);

        var baseArtifact = bundle.Base;
        if (baseArtifact is null)
        {
            diagnostics.Add(Error(CodeMissingField, "$.base", "Missing required object: 'base'."));
            return;
        }

        ValidateId(diagnostics, "$.base.artifact_id", baseArtifact.ArtifactId);
        ValidateRequiredInt32(diagnostics, "$.base.format_version", baseArtifact.FormatVersion, "format_version");
        ValidateRequiredString(diagnostics, "$.base.artifact_id", baseArtifact.ArtifactId, "artifact_id");

        if (baseArtifact.Flows is null)
        {
            diagnostics.Add(Error(CodeMissingField, "$.base.flows", "Missing required object: 'flows'."));
        }
        else
        {
            ValidateFlows(baseArtifact.Flows, registry, catalog, diagnostics);
        }

        if (bundle.Overlays is not null)
        {
            ValidateOverlays(bundle, registry, catalog, diagnostics);
        }
    }

    private static void ValidateUnknownFields(ArtifactBundle bundle, List<ArtifactDiagnostic> diagnostics)
    {
        var unknownFields = bundle.UnknownFields;
        if (unknownFields.Count == 0)
        {
            return;
        }

        var fields = unknownFields.ToArray();
        Array.Sort(fields, static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));

        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            diagnostics.Add(Error(CodeUnknownField, field.Path, $"Unknown field '{field.Name}'."));
        }
    }

    private static void ValidateFlows(
        IReadOnlyDictionary<string, ArtifactFlow> flows,
        FlowRegistry registry,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        foreach (var flowId in flows.Keys.OrderBy(static x => x, StringComparer.Ordinal))
        {
            ValidateId(diagnostics, $"$.base.flows.{flowId}", flowId);

            if (string.IsNullOrEmpty(flowId))
            {
                diagnostics.Add(Error(CodeMissingField, "$.base.flows", "Flow id must not be empty."));
                continue;
            }

            if (!registry.Contains(flowId))
            {
                diagnostics.Add(Error(CodeUnknownFlowId, $"$.base.flows.{flowId}", $"Unknown flow_id '{flowId}'."));
            }

            var flow = flows[flowId];
            if (flow.Slots is null)
            {
                diagnostics.Add(Error(CodeMissingField, $"$.base.flows.{flowId}.slots", "Missing required object: 'slots'."));
                continue;
            }

            foreach (var slotId in flow.Slots.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                ValidateId(diagnostics, $"$.base.flows.{flowId}.slots.{slotId}", slotId);

                if (string.IsNullOrEmpty(slotId))
                {
                    diagnostics.Add(Error(CodeMissingField, $"$.base.flows.{flowId}.slots", "Slot id must not be empty."));
                    continue;
                }

                if (registry.TryGetDeclaredSlotIds(flowId, out var declaredSlotIds) && !declaredSlotIds.Contains(slotId))
                {
                    diagnostics.Add(Error(
                        CodeUnknownSlotId,
                        $"$.base.flows.{flowId}.slots.{slotId}",
                        $"Unknown slot_id '{slotId}' for flow_id '{flowId}'."));
                }

                ValidateBaseSlot(flowId, slotId, flow.Slots[slotId], catalog, diagnostics);
            }
        }
    }

    private static void ValidateBaseSlot(
        string flowId,
        string slotId,
        ArtifactSlot slot,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        var path = $"$.base.flows.{flowId}.slots.{slotId}";

        var hasCalls = slot.Calls is not null;
        var hasSteps = slot.Steps is not null;

        if (hasCalls && hasSteps)
        {
            diagnostics.Add(Error(
                CodeIllegalSlotShape,
                path,
                "Slot must not contain both 'calls' and 'steps'."));
            return;
        }

        if (!hasCalls && !hasSteps)
        {
            diagnostics.Add(Error(
                CodeIllegalSlotShape,
                path,
                "Slot must contain either 'calls' (parallel) or 'steps' (pipeline)."));
            return;
        }

        if (slot.Calls is not null)
        {
            for (var i = 0; i < slot.Calls.Count; i++)
            {
                ValidateCall($"{path}.calls[{i}]", slot.Calls[i], catalog, diagnostics);
            }
        }

        if (slot.Steps is not null)
        {
            for (var i = 0; i < slot.Steps.Count; i++)
            {
                ValidateStep($"{path}.steps[{i}]", slot.Steps[i], catalog, diagnostics);
            }
        }
    }

    private static void ValidateCall(
        string path,
        ArtifactCall call,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        ValidateId(diagnostics, $"{path}.call_id", call.CallId);
        ValidateId(diagnostics, $"{path}.use", call.Use);

        ValidateRequiredString(diagnostics, $"{path}.call_id", call.CallId, "call_id");
        ValidateRequiredString(diagnostics, $"{path}.use", call.Use, "use");
        ValidateRequiredBool(diagnostics, $"{path}.enabled", call.Enabled, "enabled");

        if (!string.IsNullOrEmpty(call.Use) && !catalog.Contains(call.Use))
        {
            diagnostics.Add(Error(
                CodeUnknownModuleTypeId,
                $"{path}.use",
                $"Unknown module_type_id '{call.Use}'."));
        }
    }

    private static void ValidateStep(
        string path,
        ArtifactStep step,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        ValidateId(diagnostics, $"{path}.step_id", step.StepId);
        ValidateId(diagnostics, $"{path}.use", step.Use);

        ValidateRequiredString(diagnostics, $"{path}.step_id", step.StepId, "step_id");
        ValidateRequiredString(diagnostics, $"{path}.use", step.Use, "use");
        ValidateRequiredBool(diagnostics, $"{path}.enabled", step.Enabled, "enabled");

        if (!string.IsNullOrEmpty(step.Use) && !catalog.Contains(step.Use))
        {
            diagnostics.Add(Error(
                CodeUnknownModuleTypeId,
                $"{path}.use",
                $"Unknown module_type_id '{step.Use}'."));
        }
    }

    private static void ValidateOverlays(
        ArtifactBundle bundle,
        FlowRegistry registry,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        var overlays = bundle.Overlays!;

        var baseFlows = bundle.Base?.Flows;

        for (var i = 0; i < overlays.Count; i++)
        {
            var overlay = overlays[i];
            var overlayPath = $"$.overlays[{i}]";

            ValidateId(diagnostics, $"{overlayPath}.overlay_id", overlay.OverlayId);
            ValidateRequiredString(diagnostics, $"{overlayPath}.layer", overlay.Layer, "layer");
            ValidateRequiredString(diagnostics, $"{overlayPath}.overlay_id", overlay.OverlayId, "overlay_id");

            if (overlay.Selector is not null)
            {
                diagnostics.Add(Error(
                    CodeUnsupportedOverlaySelector,
                    $"{overlayPath}.selector",
                    "overlay.selector is not supported yet. Remove it until selector semantics are implemented."));
            }

            if (overlay.Flows is null)
            {
                continue;
            }

            foreach (var flowId in overlay.Flows.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                ValidateId(diagnostics, $"{overlayPath}.flows.{flowId}", flowId);

                if (string.IsNullOrEmpty(flowId))
                {
                    diagnostics.Add(Error(CodeMissingField, $"{overlayPath}.flows", "Flow id must not be empty."));
                    continue;
                }

                if (!registry.Contains(flowId))
                {
                    diagnostics.Add(Error(CodeUnknownFlowId, $"{overlayPath}.flows.{flowId}", $"Unknown flow_id '{flowId}'."));
                }

                var flow = overlay.Flows[flowId];
                if (flow.Slots is null)
                {
                    diagnostics.Add(Error(CodeMissingField, $"{overlayPath}.flows.{flowId}.slots", "Missing required object: 'slots'."));
                    continue;
                }

                ArtifactFlow? baseFlow = null;
                if (baseFlows is not null)
                {
                    baseFlows.TryGetValue(flowId, out baseFlow);
                }

                foreach (var slotId in flow.Slots.Keys.OrderBy(static x => x, StringComparer.Ordinal))
                {
                    ValidateId(diagnostics, $"{overlayPath}.flows.{flowId}.slots.{slotId}", slotId);

                    if (string.IsNullOrEmpty(slotId))
                    {
                        diagnostics.Add(Error(CodeMissingField, $"{overlayPath}.flows.{flowId}.slots", "Slot id must not be empty."));
                        continue;
                    }

                    if (registry.TryGetDeclaredSlotIds(flowId, out var declaredSlotIds) && !declaredSlotIds.Contains(slotId))
                    {
                        diagnostics.Add(Error(
                            CodeUnknownSlotId,
                            $"{overlayPath}.flows.{flowId}.slots.{slotId}",
                            $"Unknown slot_id '{slotId}' for flow_id '{flowId}'."));
                    }

                    ArtifactSlot? baseSlot = null;
                    if (baseFlow?.Slots is not null)
                    {
                        baseFlow.Slots.TryGetValue(slotId, out baseSlot);
                    }
                    ValidateOverlaySlot(
                        $"{overlayPath}.flows.{flowId}.slots.{slotId}",
                        flow.Slots[slotId],
                        baseSlot,
                        catalog,
                        diagnostics);
                }
            }
        }
    }

    private static void ValidateOverlaySlot(
        string path,
        ArtifactOverlaySlot slot,
        ArtifactSlot? baseSlot,
        ModuleCatalog catalog,
        List<ArtifactDiagnostic> diagnostics)
    {
        var hasCallOverrides = slot.CallOverrides is not null;
        var hasStepOverrides = slot.StepOverrides is not null;

        if (hasCallOverrides && hasStepOverrides)
        {
            diagnostics.Add(Error(CodeIllegalSlotShape, path, "Overlay slot must not contain both 'call_overrides' and 'step_overrides'."));
            return;
        }

        if (baseSlot is not null)
        {
            var baseHasCalls = baseSlot.Calls is not null;
            var baseHasSteps = baseSlot.Steps is not null;

            if (baseHasCalls && hasStepOverrides)
            {
                diagnostics.Add(Error(CodeSlotShapeMismatch, path, "Overlay uses 'step_overrides' but base slot is 'calls' (parallel)."));
            }

            if (baseHasSteps && hasCallOverrides)
            {
                diagnostics.Add(Error(CodeSlotShapeMismatch, path, "Overlay uses 'call_overrides' but base slot is 'steps' (pipeline)."));
            }
        }

        if (slot.CallOverrides is not null)
        {
            foreach (var callId in slot.CallOverrides.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                ValidateId(diagnostics, $"{path}.call_overrides.{callId}", callId);

                var callOverride = slot.CallOverrides[callId];
                if (!string.IsNullOrEmpty(callOverride.Use) && !catalog.Contains(callOverride.Use))
                {
                    diagnostics.Add(Error(
                        CodeUnknownModuleTypeId,
                        $"{path}.call_overrides.{callId}.use",
                        $"Unknown module_type_id '{callOverride.Use}'."));
                }
            }
        }

        if (slot.StepOverrides is not null)
        {
            foreach (var stepId in slot.StepOverrides.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                ValidateId(diagnostics, $"{path}.step_overrides.{stepId}", stepId);

                var stepOverride = slot.StepOverrides[stepId];
                if (!string.IsNullOrEmpty(stepOverride.Use) && !catalog.Contains(stepOverride.Use))
                {
                    diagnostics.Add(Error(
                        CodeUnknownModuleTypeId,
                        $"{path}.step_overrides.{stepId}.use",
                        $"Unknown module_type_id '{stepOverride.Use}'."));
                }
            }
        }
    }

    private static void ValidateRequiredString(
        List<ArtifactDiagnostic> diagnostics,
        string path,
        string? value,
        string fieldName)
    {
        if (string.IsNullOrEmpty(value))
        {
            diagnostics.Add(Error(CodeMissingField, path, $"Missing required field: '{fieldName}'."));
        }
    }

    private static void ValidateRequiredInt32(
        List<ArtifactDiagnostic> diagnostics,
        string path,
        int? value,
        string fieldName)
    {
        if (value is null)
        {
            diagnostics.Add(Error(CodeMissingField, path, $"Missing required field: '{fieldName}'."));
        }
    }

    private static void ValidateRequiredBool(
        List<ArtifactDiagnostic> diagnostics,
        string path,
        bool? value,
        string fieldName)
    {
        if (value is null)
        {
            diagnostics.Add(Error(CodeMissingField, path, $"Missing required field: '{fieldName}'."));
        }
    }

    private static void ValidateId(List<ArtifactDiagnostic> diagnostics, string path, string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        if (!IsSnakeCaseId(id))
        {
            diagnostics.Add(new ArtifactDiagnostic(
                Severity: ArtifactDiagnosticSeverity.Warning,
                Code: CodeIdNotSnakeCase,
                Message: $"Id '{id}' must match [a-z0-9_]+.",
                Path: path));
        }
    }

    private static bool IsSnakeCaseId(string value)
    {
        foreach (var c in value)
        {
            if (c is >= 'a' and <= 'z')
            {
                continue;
            }

            if (c is >= '0' and <= '9')
            {
                continue;
            }

            if (c == '_')
            {
                continue;
            }

            return false;
        }

        return value.Length != 0;
    }

    private static ArtifactDiagnostic Error(string code, string path, string message)
        => new(
            Severity: ArtifactDiagnosticSeverity.Error,
            Code: code,
            Message: message,
            Path: path);
}
