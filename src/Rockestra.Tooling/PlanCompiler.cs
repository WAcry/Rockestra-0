using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rockestra.Core;

namespace Rockestra.Tooling;

public enum PlanDiagnosticSeverity
{
    Error = 0,
    Warning = 1,
}

public readonly record struct PlanDiagnostic(
    PlanDiagnosticSeverity Severity,
    string Code,
    string Message,
    string Path);

public sealed class PlanCompilationResult
{
    public PlanCompilationResult(PlanInstance? plan, IReadOnlyList<PlanDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Plan = plan;
        Diagnostics = diagnostics;
    }

    public PlanInstance? Plan { get; }

    public IReadOnlyList<PlanDiagnostic> Diagnostics { get; }

    public bool HasErrors => Diagnostics.Any(static x => x.Severity == PlanDiagnosticSeverity.Error);
}

public static class PlanCompiler
{
    private const string CodeArgsBindingFailed = "RK4001";
    private const string CodeUnknownModuleTypeId = "RK4002";
    private const string CodeMissingCallId = "RK4003";
    private const string CodeMissingStepId = "RK4004";
    private const string CodeMissingModuleTypeId = "RK4005";
    private const string CodeUnknownFlowId = "RK4006";
    private const string CodeUnknownSlotId = "RK4007";
    private const string CodeUnsupportedOverlaySelector = "RK4008";
    private const string CodeParallelSignatureMismatch = "RK4101";
    private const string CodeParallelEmptyCalls = "RK4102";
    private const string CodePipelineTypeMismatch = "RK4201";
    private const string CodePipelineEmptySteps = "RK4202";
    private const string CodePipelineDisabledTypeChangingStep = "RK4203";
    private const string CodePipelineUnknownStepOverride = "RK4301";

    private static readonly JsonSerializerOptions s_argsJsonOptions = CreateArgsJsonOptions();
    private static readonly JsonElement s_emptyArgs = CreateEmptyArgs();

    private static JsonSerializerOptions CreateArgsJsonOptions()
    {
        // Important: ConfigDsl emits snake_case JSON (e.g. "timeout_ms"). Args binding must use the same policy.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = SnakeCaseLowerNamingPolicy.Instance,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

        return options;
    }

    private sealed class SnakeCaseLowerNamingPolicy : JsonNamingPolicy
    {
        public static readonly SnakeCaseLowerNamingPolicy Instance = new();

        public override string ConvertName(string name) => ToSnakeCaseLower(name);

        private static string ToSnakeCaseLower(string name)
        {
            ArgumentNullException.ThrowIfNull(name);

            if (name.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(name.Length + Math.Min(2, name.Length / 2));

            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];

                if (c == '_')
                {
                    sb.Append('_');
                    continue;
                }

                if (!char.IsUpper(c))
                {
                    sb.Append(c);
                    continue;
                }

                if (i > 0 && sb[^1] != '_')
                {
                    var prev = name[i - 1];
                    var nextIsLower = i + 1 < name.Length && char.IsLower(name[i + 1]);

                    if (char.IsLower(prev) || nextIsLower)
                    {
                        sb.Append('_');
                    }
                }

                sb.Append(char.ToLowerInvariant(c));
            }

            return sb.ToString();
        }
    }

    private static JsonElement CreateEmptyArgs()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    public static PlanCompilationResult Compile(
        ArtifactBundle bundle,
        FlowRegistry registry,
        ModuleCatalog catalog,
        string? blueprintVersion = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(catalog);

        var resolvedBlueprintVersion = ResolveBlueprintVersion(blueprintVersion);

        var diagnostics = new List<PlanDiagnostic>();

        var baseArtifact = bundle.Base;
        if (baseArtifact?.Flows is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4000",
                Message: "Missing required object: 'base.flows'.",
                Path: "$.base.flows"));
            return new PlanCompilationResult(plan: null, diagnostics);
        }

        ValidateRegistryReferences(bundle, registry, diagnostics);
        ValidateUnsupportedOverlaySelectors(bundle, diagnostics);

        var builder = new PlanInstanceBuilder();
        var overlays = bundle.Overlays;

        foreach (var flowId in baseArtifact.Flows.Keys.OrderBy(static x => x, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(flowId) && !registry.Contains(flowId))
            {
                continue;
            }

            IReadOnlySet<string>? declaredSlotIds = null;
            if (!string.IsNullOrEmpty(flowId) && registry.TryGetDeclaredSlotIds(flowId, out var declared))
            {
                declaredSlotIds = declared;
            }

            var flow = baseArtifact.Flows[flowId];
            if (flow.Slots is null)
            {
                continue;
            }

            foreach (var slotId in flow.Slots.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                if (declaredSlotIds is not null && !string.IsNullOrEmpty(slotId) && !declaredSlotIds.Contains(slotId))
                {
                    continue;
                }

                var slot = flow.Slots[slotId];
                var plan = CompileSlot(flowId, slotId, slot, overlays, catalog, diagnostics);
                if (plan is not null)
                {
                    builder.Add(flowId, plan);
                }
            }
        }

        if (diagnostics.Any(static x => x.Severity == PlanDiagnosticSeverity.Error))
        {
            return new PlanCompilationResult(plan: null, diagnostics);
        }

        var artifactHash = ArtifactBundleJson.ComputeCanonicalSha256Hex(bundle);
        var engineVersion = ToolingInfo.Version;
        var planId = ComputePlanId(resolvedBlueprintVersion, artifactHash, engineVersion);
        var metadata = new PlanMetadata(
            planId,
            artifactHash,
            resolvedBlueprintVersion,
            engineVersion,
            artifactId: baseArtifact.ArtifactId);

        return new PlanCompilationResult(builder.Build(metadata), diagnostics);
    }

    private static void ValidateUnsupportedOverlaySelectors(ArtifactBundle bundle, List<PlanDiagnostic> diagnostics)
    {
        var overlays = bundle.Overlays;
        if (overlays is null)
        {
            return;
        }

        for (var i = 0; i < overlays.Count; i++)
        {
            var selector = overlays[i].Selector;
            if (selector is null)
            {
                continue;
            }

            var overlayId = overlays[i].OverlayId;
            var overlayIdLabel = string.IsNullOrEmpty(overlayId) ? "unknown" : overlayId;

            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeUnsupportedOverlaySelector,
                Message: $"overlay.selector is not supported yet. overlay_id='{overlayIdLabel}'.",
                Path: $"$.overlays[{i}].selector"));
        }
    }

    private static void ValidateRegistryReferences(
        ArtifactBundle bundle,
        FlowRegistry registry,
        List<PlanDiagnostic> diagnostics)
    {
        var baseFlows = bundle.Base?.Flows;
        if (baseFlows is not null)
        {
            foreach (var flowId in baseFlows.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(flowId))
                {
                    continue;
                }

                if (!registry.Contains(flowId))
                {
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodeUnknownFlowId,
                        Message: $"Unknown flow_id '{flowId}'.",
                        Path: $"$.base.flows.{flowId}"));
                    continue;
                }

                if (!registry.TryGetDeclaredSlotIds(flowId, out var declaredSlotIds))
                {
                    continue;
                }

                var flow = baseFlows[flowId];
                if (flow.Slots is null)
                {
                    continue;
                }

                foreach (var slotId in flow.Slots.Keys.OrderBy(static x => x, StringComparer.Ordinal))
                {
                    if (string.IsNullOrEmpty(slotId))
                    {
                        continue;
                    }

                    if (!declaredSlotIds.Contains(slotId))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodeUnknownSlotId,
                            Message: $"Unknown slot_id '{slotId}' for flow_id '{flowId}'.",
                            Path: $"$.base.flows.{flowId}.slots.{slotId}"));
                    }
                }
            }
        }

        var overlays = bundle.Overlays;
        if (overlays is null || overlays.Count == 0)
        {
            return;
        }

        for (var i = 0; i < overlays.Count; i++)
        {
            var flows = overlays[i].Flows;
            if (flows is null)
            {
                continue;
            }

            foreach (var flowId in flows.Keys.OrderBy(static x => x, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(flowId))
                {
                    continue;
                }

                if (!registry.Contains(flowId))
                {
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodeUnknownFlowId,
                        Message: $"Unknown flow_id '{flowId}'.",
                        Path: $"$.overlays[{i}].flows.{flowId}"));
                    continue;
                }

                if (!registry.TryGetDeclaredSlotIds(flowId, out var declaredSlotIds))
                {
                    continue;
                }

                var flow = flows[flowId];
                if (flow.Slots is null)
                {
                    continue;
                }

                foreach (var slotId in flow.Slots.Keys.OrderBy(static x => x, StringComparer.Ordinal))
                {
                    if (string.IsNullOrEmpty(slotId))
                    {
                        continue;
                    }

                    if (!declaredSlotIds.Contains(slotId))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodeUnknownSlotId,
                            Message: $"Unknown slot_id '{slotId}' for flow_id '{flowId}'.",
                            Path: $"$.overlays[{i}].flows.{flowId}.slots.{slotId}"));
                    }
                }
            }
        }
    }

    private static string ResolveBlueprintVersion(string? blueprintVersion)
    {
        if (blueprintVersion is null)
        {
            var entryAssembly = Assembly.GetEntryAssembly();
            var version = entryAssembly?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            return string.IsNullOrEmpty(version) ? "unknown" : version;
        }

        if (blueprintVersion.Length == 0)
        {
            throw new ArgumentException("Blueprint version must not be empty.", nameof(blueprintVersion));
        }

        return blueprintVersion;
    }

    private static string ComputePlanId(string blueprintVersion, string artifactHash, string engineVersion)
    {
        var data = Encoding.UTF8.GetBytes(
            $"blueprint_version:{blueprintVersion}\nartifact_hash:{artifactHash}\nengine_version:{engineVersion}\n");
        var hash = SHA256.HashData(data);
        return Convert.ToHexString(hash);
    }

    private static ISlotPlan? CompileSlot(
        string flowId,
        string slotId,
        ArtifactSlot slot,
        IReadOnlyList<ArtifactOverlay>? overlays,
        ModuleCatalog catalog,
        List<PlanDiagnostic> diagnostics)
    {
        var overlaySlots = GetOverlaySlots(flowId, slotId, overlays);

        var hasCalls = slot.Calls is not null;
        var hasSteps = slot.Steps is not null;

        if (hasCalls == hasSteps)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4100",
                Message: "Slot must contain either 'calls' (parallel) or 'steps' (pipeline).",
                Path: $"$.base.flows.{flowId}.slots.{slotId}"));
            return null;
        }

        if (slot.Calls is not null)
        {
            var effective = ApplyCallOverrides(slot.Calls, overlaySlots);
            return CompileParallelSlot(flowId, slotId, effective, catalog, diagnostics);
        }

        var steps = ApplyStepOverrides(flowId, slotId, slot.Steps!, overlaySlots, diagnostics);
        return CompilePipelineSlot(flowId, slotId, steps, catalog, diagnostics);
    }

    private static IReadOnlyList<ArtifactOverlaySlot> GetOverlaySlots(
        string flowId,
        string slotId,
        IReadOnlyList<ArtifactOverlay>? overlays)
    {
        if (overlays is null || overlays.Count == 0)
        {
            return Array.Empty<ArtifactOverlaySlot>();
        }

        List<ArtifactOverlaySlot>? matches = null;

        for (var i = 0; i < overlays.Count; i++)
        {
            var overlay = overlays[i];
            var flows = overlay.Flows;
            if (flows is null || !flows.TryGetValue(flowId, out var flow) || flow.Slots is null)
            {
                continue;
            }

            if (!flow.Slots.TryGetValue(slotId, out var slot) || slot is null)
            {
                continue;
            }

            matches ??= new List<ArtifactOverlaySlot>();
            matches.Add(slot);
        }

        return matches ?? (IReadOnlyList<ArtifactOverlaySlot>)Array.Empty<ArtifactOverlaySlot>();
    }

    private static IReadOnlyList<ArtifactCall> ApplyCallOverrides(
        IReadOnlyList<ArtifactCall> baseCalls,
        IReadOnlyList<ArtifactOverlaySlot> overlaySlots)
    {
        if (overlaySlots.Count == 0)
        {
            return baseCalls;
        }

        var effectiveBaseCalls = baseCalls.ToArray();

        var baseIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < effectiveBaseCalls.Length; i++)
        {
            var callId = effectiveBaseCalls[i].CallId;
            if (!string.IsNullOrEmpty(callId))
            {
                baseIndexById[callId] = i;
            }
        }

        Dictionary<string, ArtifactCall>? additions = null;

        for (var i = 0; i < overlaySlots.Count; i++)
        {
            var overrides = overlaySlots[i].CallOverrides;
            if (overrides is null)
            {
                continue;
            }

            foreach (var (callId, overrideValue) in overrides)
            {
                if (string.IsNullOrEmpty(callId))
                {
                    continue;
                }

                if (baseIndexById.TryGetValue(callId, out var baseIndex))
                {
                    effectiveBaseCalls[baseIndex] = ApplyCallOverride(effectiveBaseCalls[baseIndex], overrideValue);
                    continue;
                }

                additions ??= new Dictionary<string, ArtifactCall>(StringComparer.Ordinal);

                if (additions.TryGetValue(callId, out var existing))
                {
                    additions[callId] = ApplyCallOverride(existing, overrideValue);
                }
                else
                {
                    additions[callId] = NewCallFromOverride(callId, overrideValue);
                }
            }
        }

        if (additions is null || additions.Count == 0)
        {
            return effectiveBaseCalls;
        }

        var addedIds = additions.Keys.ToArray();
        Array.Sort(addedIds, StringComparer.Ordinal);

        var combined = new List<ArtifactCall>(effectiveBaseCalls.Length + additions.Count);
        combined.AddRange(effectiveBaseCalls);

        for (var i = 0; i < addedIds.Length; i++)
        {
            combined.Add(additions[addedIds[i]]);
        }

        return combined;
    }

    private static ArtifactCall ApplyCallOverride(ArtifactCall call, ArtifactCallOverride overrideValue)
        => call with
        {
            Use = overrideValue.Use ?? call.Use,
            Enabled = overrideValue.Enabled ?? call.Enabled,
            Args = overrideValue.Args ?? call.Args,
            Policies = overrideValue.Policies ?? call.Policies,
        };

    private static ArtifactCall NewCallFromOverride(string callId, ArtifactCallOverride overrideValue)
        => new(
            CallId: callId,
            Use: overrideValue.Use,
            Enabled: overrideValue.Enabled ?? true,
            Args: overrideValue.Args,
            Policies: overrideValue.Policies);

    private static IReadOnlyList<ArtifactStep> ApplyStepOverrides(
        string flowId,
        string slotId,
        IReadOnlyList<ArtifactStep> baseSteps,
        IReadOnlyList<ArtifactOverlaySlot> overlaySlots,
        List<PlanDiagnostic> diagnostics)
    {
        if (overlaySlots.Count == 0)
        {
            return baseSteps;
        }

        var effectiveSteps = baseSteps.ToArray();
        var baseIndexById = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < effectiveSteps.Length; i++)
        {
            var stepId = effectiveSteps[i].StepId;
            if (!string.IsNullOrEmpty(stepId))
            {
                baseIndexById[stepId] = i;
            }
        }

        for (var i = 0; i < overlaySlots.Count; i++)
        {
            var overrides = overlaySlots[i].StepOverrides;
            if (overrides is null)
            {
                continue;
            }

            foreach (var (stepId, overrideValue) in overrides)
            {
                if (string.IsNullOrEmpty(stepId))
                {
                    continue;
                }

                if (!baseIndexById.TryGetValue(stepId, out var baseIndex))
                {
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePipelineUnknownStepOverride,
                        Message: $"Pipeline overlays cannot add new steps. step_id='{stepId}'.",
                        Path: $"$.base.flows.{flowId}.slots.{slotId}.steps"));
                    continue;
                }

                effectiveSteps[baseIndex] = ApplyStepOverride(effectiveSteps[baseIndex], overrideValue);
            }
        }

        return effectiveSteps;
    }

    private static ArtifactStep ApplyStepOverride(ArtifactStep step, ArtifactStepOverride overrideValue)
        => step with
        {
            Use = overrideValue.Use ?? step.Use,
            Enabled = overrideValue.Enabled ?? step.Enabled,
            Args = overrideValue.Args ?? step.Args,
            Policies = overrideValue.Policies ?? step.Policies,
        };

    private static ISlotPlan? CompileParallelSlot(
        string flowId,
        string slotId,
        IReadOnlyList<ArtifactCall> calls,
        ModuleCatalog catalog,
        List<PlanDiagnostic> diagnostics)
    {
        if (calls.Count == 0)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeParallelEmptyCalls,
                Message: "Parallel slot must contain at least one call to infer its signature.",
                Path: $"$.base.flows.{flowId}.slots.{slotId}.calls"));
            return null;
        }

        var slotPath = $"$.base.flows.{flowId}.slots.{slotId}";

        ModuleSignature? baselineSignature = null;
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            var path = $"{slotPath}.calls[{i}]";

            if (call is null)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingCallId,
                    Message: "Call must be a JSON object.",
                    Path: path));
                continue;
            }

            var callId = call.CallId;
            if (string.IsNullOrEmpty(callId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingCallId,
                    Message: "Missing required string: 'call_id'.",
                    Path: $"{path}.call_id"));
            }

            var moduleTypeId = call.Use;
            if (string.IsNullOrEmpty(moduleTypeId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingModuleTypeId,
                    Message: "Missing required string: 'use'.",
                    Path: $"{path}.use"));
                continue;
            }

            if (!catalog.TryGetSignature(moduleTypeId, out var signature))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeUnknownModuleTypeId,
                    Message: $"Unknown module_type_id '{moduleTypeId}'.",
                    Path: $"{path}.use"));
                continue;
            }

            baselineSignature ??= signature;

            if (signature.InputType != baselineSignature.Value.InputType || signature.OutputType != baselineSignature.Value.OutputType)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeParallelSignatureMismatch,
                    Message: $"Parallel slot requires identical module signatures. Expected='{baselineSignature.Value.InputType.Name}->{baselineSignature.Value.OutputType.Name}', Actual='{signature.InputType.Name}->{signature.OutputType.Name}'. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: path));
            }
        }

        if (diagnostics.Any(x => x.Severity == PlanDiagnosticSeverity.Error && x.Path.StartsWith(slotPath, StringComparison.Ordinal)))
        {
            return null;
        }

        var inputType = baselineSignature!.Value.InputType;
        var outputType = baselineSignature!.Value.OutputType;

        var create = typeof(ParallelSlotPlan)
            .GetMethod(nameof(ParallelSlotPlan.Create), BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(typeof(ParallelSlotPlan).FullName, nameof(ParallelSlotPlan.Create));

        var builder = create.MakeGenericMethod(inputType, outputType).Invoke(null, [slotId])
            ?? throw new InvalidOperationException("ParallelSlotPlan.Create returned null.");

        var builderType = builder.GetType();

        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            var path = $"{slotPath}.calls[{i}]";

            if (call is null)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingCallId,
                    Message: "Call must be a JSON object.",
                    Path: path));
                return null;
            }

            var callId = call.CallId;
            if (string.IsNullOrEmpty(callId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingCallId,
                    Message: "Missing required string: 'call_id'.",
                    Path: $"{path}.call_id"));
                return null;
            }

            var moduleTypeId = call.Use;
            if (string.IsNullOrEmpty(moduleTypeId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingModuleTypeId,
                    Message: "Missing required string: 'use'.",
                    Path: $"{path}.use"));
                return null;
            }

            if (!catalog.TryGetSignature(moduleTypeId, out var signature))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeUnknownModuleTypeId,
                    Message: $"Unknown module_type_id '{moduleTypeId}'.",
                    Path: $"{path}.use"));
                return null;
            }

            var argsPath = $"{path}.args";
            var argsElement = call.Args;
            var argsJson = argsElement ?? s_emptyArgs;

            object? args;
            try
            {
                args = JsonSerializer.Deserialize(argsJson, signature.ArgsType, s_argsJsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeArgsBindingFailed,
                    Message: $"Failed to bind args for module_type_id='{moduleTypeId}'. {ex.Message}",
                    Path: GetArgsErrorPath(argsPath, ex)));
                return null;
            }

            if (args is null)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeArgsBindingFailed,
                    Message: $"Failed to bind args for module_type_id='{moduleTypeId}'. Deserializer returned null.",
                    Path: argsPath));
                return null;
            }

            var callMethod = builderType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .First(static m => m is { Name: "Call", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 1);

            var typedCall = callMethod.MakeGenericMethod(signature.ArgsType);
            typedCall.Invoke(builder, [callId, moduleTypeId, args, call.Enabled ?? true]);
        }

        var build = builderType.GetMethod("Build", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException(builderType.FullName, "Build");

        return (ISlotPlan)build.Invoke(builder, parameters: null)!;
    }

    private static ISlotPlan? CompilePipelineSlot(
        string flowId,
        string slotId,
        IReadOnlyList<ArtifactStep> steps,
        ModuleCatalog catalog,
        List<PlanDiagnostic> diagnostics)
    {
        if (steps.Count == 0)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePipelineEmptySteps,
                Message: "Pipeline slot must contain at least one step to infer its signature chain.",
                Path: $"$.base.flows.{flowId}.slots.{slotId}.steps"));
            return null;
        }

        var slotPath = $"$.base.flows.{flowId}.slots.{slotId}";

        var firstStep = steps[0];
        if (firstStep is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeMissingStepId,
                Message: "Step must be a JSON object.",
                Path: $"{slotPath}.steps[0]"));
            return null;
        }

        var firstStepId = firstStep.StepId;
        var firstModuleTypeId = firstStep.Use;
        if (string.IsNullOrEmpty(firstModuleTypeId))
        {
            if (string.IsNullOrEmpty(firstStepId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingStepId,
                    Message: "Missing required string: 'step_id'.",
                    Path: $"{slotPath}.steps[0].step_id"));
            }

            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeMissingModuleTypeId,
                Message: "Missing required string: 'use'.",
                Path: $"{slotPath}.steps[0].use"));
            return null;
        }

        if (!catalog.TryGetSignature(firstModuleTypeId, out var firstSignature))
        {
            if (string.IsNullOrEmpty(firstStepId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingStepId,
                    Message: "Missing required string: 'step_id'.",
                    Path: $"{slotPath}.steps[0].step_id"));
            }

            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeUnknownModuleTypeId,
                Message: $"Unknown module_type_id '{firstModuleTypeId}'.",
                Path: $"{slotPath}.steps[0].use"));
            return null;
        }

        var startType = firstSignature.InputType;
        var currentType = startType;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var path = $"{slotPath}.steps[{i}]";

            if (step is null)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingStepId,
                    Message: "Step must be a JSON object.",
                    Path: path));
                continue;
            }

            var stepId = step.StepId;
            if (string.IsNullOrEmpty(stepId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingStepId,
                    Message: "Missing required string: 'step_id'.",
                    Path: $"{path}.step_id"));
            }

            var moduleTypeId = step.Use;
            if (string.IsNullOrEmpty(moduleTypeId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingModuleTypeId,
                    Message: "Missing required string: 'use'.",
                    Path: $"{path}.use"));
                continue;
            }

            if (!catalog.TryGetSignature(moduleTypeId, out var signature))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeUnknownModuleTypeId,
                    Message: $"Unknown module_type_id '{moduleTypeId}'.",
                    Path: $"{path}.use"));
                continue;
            }

            if (signature.InputType != currentType)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePipelineTypeMismatch,
                    Message: $"Pipeline type mismatch. ExpectedInput='{currentType.Name}', ActualInput='{signature.InputType.Name}'. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: path));
                continue;
            }

            var enabled = step.Enabled ?? true;
            if (!enabled && signature.InputType != signature.OutputType)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePipelineDisabledTypeChangingStep,
                    Message: $"Type-changing pipeline steps cannot be disabled. step_id='{step.StepId}', module_type_id='{moduleTypeId}', signature='{signature.InputType.Name}->{signature.OutputType.Name}'.",
                    Path: $"{path}.enabled"));
                continue;
            }

            if (enabled)
            {
                currentType = signature.OutputType;
            }
        }

        if (diagnostics.Any(x => x.Severity == PlanDiagnosticSeverity.Error && x.Path.StartsWith(slotPath, StringComparison.Ordinal)))
        {
            return null;
        }

        var create = typeof(PipelineSlotPlan)
            .GetMethod(nameof(PipelineSlotPlan.Create), BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(typeof(PipelineSlotPlan).FullName, nameof(PipelineSlotPlan.Create));

        object builder = create.MakeGenericMethod(startType).Invoke(null, [slotId])
            ?? throw new InvalidOperationException("PipelineSlotPlan.Create returned null.");

        var builderType = builder.GetType();
        currentType = startType;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var path = $"{slotPath}.steps[{i}]";
            if (step is null)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingStepId,
                    Message: "Step must be a JSON object.",
                    Path: path));
                return null;
            }

            var stepId = step.StepId;
            if (string.IsNullOrEmpty(stepId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingStepId,
                    Message: "Missing required string: 'step_id'.",
                    Path: $"{path}.step_id"));
                return null;
            }

            var moduleTypeId = step.Use;
            if (string.IsNullOrEmpty(moduleTypeId))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeMissingModuleTypeId,
                    Message: "Missing required string: 'use'.",
                    Path: $"{path}.use"));
                return null;
            }

            if (!catalog.TryGetSignature(moduleTypeId, out var signature))
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeUnknownModuleTypeId,
                    Message: $"Unknown module_type_id '{moduleTypeId}'.",
                    Path: $"{path}.use"));
                return null;
            }

            var argsPath = $"{path}.args";
            var argsElement = step.Args;
            var argsJson = argsElement ?? s_emptyArgs;

            object? args;
            try
            {
                args = JsonSerializer.Deserialize(argsJson, signature.ArgsType, s_argsJsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeArgsBindingFailed,
                    Message: $"Failed to bind args for module_type_id='{moduleTypeId}'. {ex.Message}",
                    Path: GetArgsErrorPath(argsPath, ex)));
                return null;
            }

            if (args is null)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeArgsBindingFailed,
                    Message: $"Failed to bind args for module_type_id='{moduleTypeId}'. Deserializer returned null.",
                    Path: argsPath));
                return null;
            }

            var enabled = step.Enabled ?? true;
            if (enabled)
            {
                var stepMethod = builderType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .First(static m => m is { Name: "Step", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 2);

                builder = stepMethod
                    .MakeGenericMethod(signature.ArgsType, signature.OutputType)
                    .Invoke(builder, [stepId, moduleTypeId, args])!;
            }
            else
            {
                var optionalStepMethod = builderType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .First(static m => m is { Name: "OptionalStep", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 1);

                builder = optionalStepMethod
                    .MakeGenericMethod(signature.ArgsType)
                    .Invoke(builder, [stepId, moduleTypeId, args, false])!;
            }

            builderType = builder.GetType();
            currentType = enabled ? signature.OutputType : currentType;
        }

        var build = builderType.GetMethod("Build", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException(builderType.FullName, "Build");

        return (ISlotPlan)build.Invoke(builder, parameters: null)!;
    }

    private static string GetArgsErrorPath(string argsPath, Exception ex)
    {
        if (ex is not JsonException jsonEx)
        {
            return argsPath;
        }

        var jsonPath = jsonEx.Path;
        if (string.IsNullOrEmpty(jsonPath) || jsonPath.Length == 1 || jsonPath[0] != '$')
        {
            return argsPath;
        }

        return argsPath + jsonPath[1..];
    }
}
