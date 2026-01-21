using System.Buffers;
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
    public PlanCompilationResult(
        PlanInstance? plan,
        IReadOnlyList<PlanDiagnostic> diagnostics,
        IReadOnlyList<OverlayMatchReportEntry>? overlayMatchReport = null)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Plan = plan;
        Diagnostics = diagnostics;
        OverlayMatchReport = overlayMatchReport;
    }

    public PlanInstance? Plan { get; }

    public IReadOnlyList<PlanDiagnostic> Diagnostics { get; }

    public IReadOnlyList<OverlayMatchReportEntry>? OverlayMatchReport { get; }

    public bool HasErrors => Diagnostics.Any(static x => x.Severity == PlanDiagnosticSeverity.Error);
}

public static class PlanCompiler
{
    private const string CodeArgsBindingFailed = "RK4001";
    private const string CodePoliciesBindingFailed = "RK4010";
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
    private const string CodePipelineGatedTypeChangingStep = "RK4204";
    private const string CodePipelineUnknownStepOverride = "RK4301";
    private const string CodeGuardrailsMaxCallsHard = "RK4401";
    private const string CodeGuardrailsMaxConcurrencyHard = "RK4402";
    private const string CodeGuardrailsMaxTimeoutMsHard = "RK4403";
    private const string CodeGuardrailsModuleNotAllowed = "RK4404";
    private const string CodeGuardrailsMaxHedgesHard = "RK4405";
    private const string CodeGuardrailsMaxRetryAttemptsHard = "RK4406";
    private const string CodeBulkheadLimitKeyRequiresSlotMaxConcurrency = "RK4501";
    private const string CodeBulkheadLimitKeyConflictingSlotMaxConcurrency = "RK4502";

    private static readonly JsonSerializerOptions s_argsJsonOptions = CreateArgsJsonOptions();
    private static readonly JsonElement s_emptyArgs = CreateEmptyArgs();

    private readonly record struct SlotMaxConcurrencyForLimitKey(string SlotId, int MaxConcurrency);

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
        string? blueprintVersion = null,
        ISlotGuardrailsProvider? guardrailsProvider = null,
        OverlaySelectorInput? selectorInput = null)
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

        var overlaySelection = SelectOverlays(bundle.Overlays, selectorInput, diagnostics);
        var overlays = overlaySelection.SelectedOverlays;
        var builder = new PlanInstanceBuilder();

        foreach (var flowId in baseArtifact.Flows.Keys.OrderBy(static x => x, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(flowId) && !registry.Contains(flowId))
            {
                continue;
            }

            var sharedLimitKeyMaxConcurrencyByKey = new Dictionary<string, SlotMaxConcurrencyForLimitKey>(StringComparer.Ordinal);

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
                var plan = CompileSlot(
                    flowId,
                    slotId,
                    flow,
                    slot,
                    overlays,
                    catalog,
                    guardrailsProvider,
                    sharedLimitKeyMaxConcurrencyByKey,
                    diagnostics);
                if (plan is not null)
                {
                    builder.Add(flowId, plan);
                }
            }
        }

        if (diagnostics.Any(static x => x.Severity == PlanDiagnosticSeverity.Error))
        {
            return new PlanCompilationResult(plan: null, diagnostics, overlaySelection.MatchReport);
        }

        var effectiveBundle = ReferenceEquals(overlays, bundle.Overlays)
            ? bundle
            : new ArtifactBundle(bundle.Base, overlays);

        var artifactHash = ArtifactBundleJson.ComputeCanonicalSha256Hex(effectiveBundle);
        var engineVersion = ToolingInfo.Version;
        var planId = ComputePlanId(resolvedBlueprintVersion, artifactHash, engineVersion);
        var metadata = new PlanMetadata(
            planId,
            artifactHash,
            resolvedBlueprintVersion,
            engineVersion,
            artifactId: baseArtifact.ArtifactId,
            appliedOverlays: overlaySelection.AppliedOverlays);

        return new PlanCompilationResult(builder.Build(metadata), diagnostics, overlaySelection.MatchReport);
    }

    private readonly record struct OverlaySelectionResult(
        IReadOnlyList<ArtifactOverlay>? SelectedOverlays,
        IReadOnlyList<OverlayMatchReportEntry>? MatchReport,
        AppliedOverlay[]? AppliedOverlays);

    private static OverlaySelectionResult SelectOverlays(
        IReadOnlyList<ArtifactOverlay>? overlays,
        OverlaySelectorInput? selectorInput,
        List<PlanDiagnostic> diagnostics)
    {
        if (overlays is null || overlays.Count == 0)
        {
            return new OverlaySelectionResult(
                SelectedOverlays: overlays,
                MatchReport: null,
                AppliedOverlays: null);
        }

        var report = new OverlayMatchReportEntry[overlays.Count];
        List<ArtifactOverlay>? selected = null;

        for (var i = 0; i < overlays.Count; i++)
        {
            var overlay = overlays[i];

            var isSelected = false;
            var reason = "unknown";

            if (overlay.Selector is null)
            {
                isSelected = true;
                reason = "no_selector";
            }
            else if (!OverlaySelectorSchema.TryParse(
                         overlay.Selector.Value,
                         $"$.overlays[{i}].selector",
                         CodeUnsupportedOverlaySelector,
                         AddSelectorDiagnostic,
                         out var selector))
            {
                isSelected = false;
                reason = "selector_schema_invalid";
            }
            else if (selectorInput is null)
            {
                isSelected = false;
                reason = "selector_input_missing";
            }
            else
            {
                var decision = OverlaySelectorEvaluator.Evaluate(selector, selectorInput);
                isSelected = decision.Matched;
                reason = decision.Reason;
            }

            report[i] = new OverlayMatchReportEntry(
                overlay.Layer ?? string.Empty,
                overlay.OverlayId ?? string.Empty,
                Matched: isSelected,
                Reason: reason);

            if (isSelected)
            {
                if (selected is not null)
                {
                    selected.Add(overlay);
                }
            }
            else if (selected is null)
            {
                selected = new List<ArtifactOverlay>(capacity: overlays.Count - 1);

                for (var j = 0; j < i; j++)
                {
                    selected.Add(overlays[j]);
                }
            }
        }

        IReadOnlyList<ArtifactOverlay>? selectedOverlays = selected is null
            ? overlays
            : selected.Count == 0 ? null : selected;

        AppliedOverlay[]? appliedOverlays = null;

        if (selectedOverlays is not null)
        {
            appliedOverlays = new AppliedOverlay[selectedOverlays.Count];

            for (var i = 0; i < appliedOverlays.Length; i++)
            {
                var overlay = selectedOverlays[i];
                appliedOverlays[i] = new AppliedOverlay(
                    Layer: overlay.Layer ?? string.Empty,
                    OverlayId: overlay.OverlayId ?? string.Empty,
                    OverlayHash: ArtifactBundleJson.ComputeCanonicalSha256Hex(overlay));
            }
        }

        return new OverlaySelectionResult(
            SelectedOverlays: selectedOverlays,
            MatchReport: report,
            AppliedOverlays: appliedOverlays);

        void AddSelectorDiagnostic(string path, string code, string message)
            => diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: code,
                Message: message,
                Path: path));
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
        ArtifactFlow flow,
        ArtifactSlot slot,
        IReadOnlyList<ArtifactOverlay>? overlays,
        ModuleCatalog catalog,
        ISlotGuardrailsProvider? guardrailsProvider,
        Dictionary<string, SlotMaxConcurrencyForLimitKey> sharedLimitKeyMaxConcurrencyByKey,
        List<PlanDiagnostic> diagnostics)
    {
        var overlaySlots = GetOverlaySlots(flowId, slotId, overlays);

        var guardrails = guardrailsProvider?.Get(flowId, slotId);
        guardrails?.Validate();

        var slotMaxConcurrency = ResolveSlotMaxConcurrency(slot.MaxConcurrency, overlaySlots);
        var slotDefaultTimeoutMs = ResolveSlotDefaultTimeoutMs(flow.DefaultTimeoutMs, slot.DefaultTimeoutMs, overlaySlots);
        var slotPath = $"$.base.flows.{flowId}.slots.{slotId}";

        var maxConcurrencyHard = guardrails?.SafetyBudgets?.MaxConcurrencyHard;
        if (maxConcurrencyHard is not null && slotMaxConcurrency > maxConcurrencyHard.Value)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeGuardrailsMaxConcurrencyHard,
                Message: $"Slot violates guardrails hard cap. max_concurrency={slotMaxConcurrency}, max_concurrency_hard={maxConcurrencyHard.Value}.",
                Path: $"{slotPath}.max_concurrency"));
            return null;
        }

        var hasCalls = slot.Calls is not null;
        var hasSteps = slot.Steps is not null;

        if (hasCalls == hasSteps)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: "RK4100",
                Message: "Slot must contain either 'calls' (parallel) or 'steps' (pipeline).",
                Path: slotPath));
            return null;
        }

        if (slot.Calls is not null)
        {
            var effective = ApplyCallOverrides(slot.Calls, overlaySlots);
            return CompileParallelSlot(
                flowId,
                slotId,
                effective,
                slotMaxConcurrency,
                slotDefaultTimeoutMs,
                catalog,
                guardrails,
                sharedLimitKeyMaxConcurrencyByKey,
                diagnostics);
        }

        var steps = ApplyStepOverrides(flowId, slotId, slot.Steps!, overlaySlots, diagnostics);
        return CompilePipelineSlot(
            flowId,
            slotId,
            steps,
            slotMaxConcurrency,
            slotDefaultTimeoutMs,
            catalog,
            guardrails,
            sharedLimitKeyMaxConcurrencyByKey,
            diagnostics);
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
        List<string>? addedOrder = null;

        for (var i = 0; i < overlaySlots.Count; i++)
        {
            var overrides = overlaySlots[i].CallOverrides;
            if (overrides is null)
            {
                continue;
            }

            List<string>? newIds = null;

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
                addedOrder ??= new List<string>();

                if (additions.TryGetValue(callId, out var existing))
                {
                    additions[callId] = ApplyCallOverride(existing, overrideValue);
                }
                else
                {
                    additions[callId] = NewCallFromOverride(callId, overrideValue);
                    (newIds ??= new List<string>()).Add(callId);
                }
            }

            if (newIds is not null)
            {
                newIds.Sort(StringComparer.Ordinal);
                addedOrder!.AddRange(newIds);
            }
        }

        if (additions is null || additions.Count == 0)
        {
            return effectiveBaseCalls;
        }

        var combined = new List<ArtifactCall>(effectiveBaseCalls.Length + additions.Count);
        combined.AddRange(effectiveBaseCalls);

        for (var i = 0; i < addedOrder!.Count; i++)
        {
            combined.Add(additions[addedOrder[i]]);
        }

        return combined;
    }

    private static ArtifactCall ApplyCallOverride(ArtifactCall call, ArtifactCallOverride overrideValue)
        => call with
        {
            Use = overrideValue.Use ?? call.Use,
            Enabled = overrideValue.Enabled ?? call.Enabled,
            Args = MergeArgs(call.Args, overrideValue.Args),
            Policies = MergePolicies(call.Policies, overrideValue.Policies),
        };

    private static ArtifactCall NewCallFromOverride(string callId, ArtifactCallOverride overrideValue)
        => new(
            CallId: callId,
            Use: overrideValue.Use,
            Enabled: overrideValue.Enabled ?? true,
            Args: MergeArgs(baseArgs: null, overrideValue.Args),
            Policies: MergePolicies(basePolicies: null, overrideValue.Policies));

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
            Args = MergeArgs(step.Args, overrideValue.Args),
            Policies = MergePolicies(step.Policies, overrideValue.Policies),
        };

    private static ISlotPlan? CompileParallelSlot(
        string flowId,
        string slotId,
        IReadOnlyList<ArtifactCall> calls,
        int slotMaxConcurrency,
        int slotDefaultTimeoutMs,
        ModuleCatalog catalog,
        SlotGuardrails? guardrails,
        Dictionary<string, SlotMaxConcurrencyForLimitKey> sharedLimitKeyMaxConcurrencyByKey,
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

        var maxCallsHard = guardrails?.SafetyBudgets?.MaxCallsHard;
        if (maxCallsHard is not null && calls.Count > maxCallsHard.Value)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeGuardrailsMaxCallsHard,
                Message: $"Slot violates guardrails hard cap. calls={calls.Count}, max_calls_hard={maxCallsHard.Value}.",
                Path: $"{slotPath}.calls"));
            return null;
        }

        ModuleSignature? baselineSignature = null;
        CallPolicy[]? policies = null;
        HashSet<string>? limitKeysInSlot = null;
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

            if (guardrails is not null)
            {
                ValidateModuleSelection(flowId, slotId, moduleTypeId, signature, catalog, guardrails, path, diagnostics);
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

            var policiesPath = $"{path}.policies";
            if (!TryBindCallPolicy(call.Policies, policiesPath, out var policy, diagnostics))
            {
                continue;
            }

            if (policy.Retry.IsEnabled &&
                catalog.TryGetMetadata(moduleTypeId, out var metadata) &&
                metadata.Semantics == ModuleSemantics.AtMostOnce)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePoliciesBindingFailed,
                    Message: $"Retry is not allowed for AtMostOnce modules. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.retry"));
                continue;
            }

            if (policy.Hedge.IsEnabled &&
                catalog.TryGetMetadata(moduleTypeId, out metadata) &&
                metadata.Semantics == ModuleSemantics.AtMostOnce)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePoliciesBindingFailed,
                    Message: $"Hedge is not allowed for AtMostOnce modules. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.hedge"));
                continue;
            }

            if (policy.Shadow.IsEnabled &&
                catalog.TryGetMetadata(moduleTypeId, out metadata) &&
                metadata.Semantics == ModuleSemantics.AtMostOnce)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePoliciesBindingFailed,
                    Message: $"Shadow is not allowed for AtMostOnce modules. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.shadow"));
                continue;
            }

            if (!policy.HasTimeout && slotDefaultTimeoutMs != 0)
            {
                policy = policy.WithTimeoutMs(slotDefaultTimeoutMs);
            }

            var limitKey = policy.Bulkhead.LimitKey;
            if (limitKey is not null)
            {
                if ((limitKeysInSlot ??= new HashSet<string>(StringComparer.Ordinal)).Add(limitKey))
                {
                    ValidateBulkheadLimitKeyUsage(
                        flowId,
                        slotId,
                        slotMaxConcurrency,
                        limitKey,
                        limitKeyPath: $"{policiesPath}.bulkhead.limit_key",
                        sharedLimitKeyMaxConcurrencyByKey,
                        diagnostics);
                }
            }

            var maxTimeoutMsHard = guardrails?.SafetyBudgets?.MaxTimeoutMsHard;
            if (maxTimeoutMsHard is not null && policy.TimeoutMs == 0)
            {
                policy = policy.WithTimeoutMs(maxTimeoutMsHard.Value);
            }

            if (maxTimeoutMsHard is not null && policy.TimeoutMs > maxTimeoutMsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxTimeoutMsHard,
                    Message: $"Call violates guardrails hard cap. timeout_ms={policy.TimeoutMs}, max_timeout_ms_hard={maxTimeoutMsHard.Value}. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.timeout_ms"));
                continue;
            }

            if (maxTimeoutMsHard is not null &&
                policy.Shadow.IsEnabled &&
                policy.Shadow.TimeoutMs > 0 &&
                policy.Shadow.TimeoutMs > maxTimeoutMsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxTimeoutMsHard,
                    Message: $"Call violates guardrails hard cap. shadow.timeout_ms={policy.Shadow.TimeoutMs}, max_timeout_ms_hard={maxTimeoutMsHard.Value}. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.shadow.timeout_ms"));
                continue;
            }

            if (maxTimeoutMsHard is not null &&
                policy.Shadow.IsEnabled &&
                policy.Shadow.CapMs > maxTimeoutMsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxTimeoutMsHard,
                    Message: $"Call violates guardrails hard cap. shadow.cap_ms={policy.Shadow.CapMs}, max_timeout_ms_hard={maxTimeoutMsHard.Value}. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.shadow.cap_ms"));
                continue;
            }

            var maxRetryAttemptsHard = guardrails?.SafetyBudgets?.MaxRetryAttemptsHard;
            if (maxRetryAttemptsHard is not null && policy.Retry.IsEnabled && policy.Retry.MaxAttempts > maxRetryAttemptsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxRetryAttemptsHard,
                    Message: $"Call violates guardrails hard cap. max_attempts={policy.Retry.MaxAttempts}, max_retry_attempts_hard={maxRetryAttemptsHard.Value}. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.retry.max_attempts"));
                continue;
            }

            var maxHedgesHard = guardrails?.SafetyBudgets?.MaxHedgesHard;
            if (maxHedgesHard is not null && policy.Hedge.IsEnabled && policy.Hedge.MaxHedges > maxHedgesHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxHedgesHard,
                    Message: $"Call violates guardrails hard cap. max_hedges={policy.Hedge.MaxHedges}, max_hedges_hard={maxHedgesHard.Value}. call_id='{call.CallId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.hedge.max_hedges"));
                continue;
            }

            policies ??= new CallPolicy[calls.Count];
            policies[i] = policy;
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

        var builder = create.MakeGenericMethod(inputType, outputType).Invoke(null, [slotId, slotMaxConcurrency])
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

            var policy = policies is null ? default : policies[i];
            typedCall.Invoke(builder, [callId, moduleTypeId, args, call.Enabled ?? true, policy]);
        }

        var build = builderType.GetMethod("Build", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException(builderType.FullName, "Build");

        return (ISlotPlan)build.Invoke(builder, parameters: null)!;
    }

    private static ISlotPlan? CompilePipelineSlot(
        string flowId,
        string slotId,
        IReadOnlyList<ArtifactStep> steps,
        int slotMaxConcurrency,
        int slotDefaultTimeoutMs,
        ModuleCatalog catalog,
        SlotGuardrails? guardrails,
        Dictionary<string, SlotMaxConcurrencyForLimitKey> sharedLimitKeyMaxConcurrencyByKey,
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

        var maxCallsHard = guardrails?.SafetyBudgets?.MaxCallsHard;
        if (maxCallsHard is not null && steps.Count > maxCallsHard.Value)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeGuardrailsMaxCallsHard,
                Message: $"Slot violates guardrails hard cap. calls={steps.Count}, max_calls_hard={maxCallsHard.Value}.",
                Path: $"{slotPath}.steps"));
            return null;
        }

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
        var policies = new CallPolicy[steps.Count];
        HashSet<string>? limitKeysInSlot = null;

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

            if (guardrails is not null)
            {
                ValidateModuleSelection(flowId, slotId, moduleTypeId, signature, catalog, guardrails, path, diagnostics);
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

            var policiesPath = $"{path}.policies";
            if (!TryBindCallPolicy(step.Policies, policiesPath, out var policy, diagnostics))
            {
                continue;
            }

            if (policy.Retry.IsEnabled &&
                catalog.TryGetMetadata(moduleTypeId, out var metadata) &&
                metadata.Semantics == ModuleSemantics.AtMostOnce)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePoliciesBindingFailed,
                    Message: $"Retry is not allowed for AtMostOnce modules. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.retry"));
                continue;
            }

            if (policy.Hedge.IsEnabled &&
                catalog.TryGetMetadata(moduleTypeId, out metadata) &&
                metadata.Semantics == ModuleSemantics.AtMostOnce)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePoliciesBindingFailed,
                    Message: $"Hedge is not allowed for AtMostOnce modules. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.hedge"));
                continue;
            }

            if (policy.Shadow.IsEnabled &&
                catalog.TryGetMetadata(moduleTypeId, out metadata) &&
                metadata.Semantics == ModuleSemantics.AtMostOnce)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePoliciesBindingFailed,
                    Message: $"Shadow is not allowed for AtMostOnce modules. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.shadow"));
                continue;
            }

            if (!policy.HasTimeout && slotDefaultTimeoutMs != 0)
            {
                policy = policy.WithTimeoutMs(slotDefaultTimeoutMs);
            }

            var limitKey = policy.Bulkhead.LimitKey;
            if (limitKey is not null && (limitKeysInSlot ??= new HashSet<string>(StringComparer.Ordinal)).Add(limitKey))
            {
                ValidateBulkheadLimitKeyUsage(
                    flowId,
                    slotId,
                    slotMaxConcurrency,
                    limitKey,
                    limitKeyPath: $"{policiesPath}.bulkhead.limit_key",
                    sharedLimitKeyMaxConcurrencyByKey,
                    diagnostics);
            }

            var maxTimeoutMsHard = guardrails?.SafetyBudgets?.MaxTimeoutMsHard;
            if (maxTimeoutMsHard is not null && policy.TimeoutMs == 0)
            {
                policy = policy.WithTimeoutMs(maxTimeoutMsHard.Value);
            }

            if (maxTimeoutMsHard is not null && policy.TimeoutMs > maxTimeoutMsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxTimeoutMsHard,
                    Message: $"Call violates guardrails hard cap. timeout_ms={policy.TimeoutMs}, max_timeout_ms_hard={maxTimeoutMsHard.Value}. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.timeout_ms"));
                continue;
            }

            if (maxTimeoutMsHard is not null &&
                policy.Shadow.IsEnabled &&
                policy.Shadow.TimeoutMs > 0 &&
                policy.Shadow.TimeoutMs > maxTimeoutMsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxTimeoutMsHard,
                    Message: $"Call violates guardrails hard cap. shadow.timeout_ms={policy.Shadow.TimeoutMs}, max_timeout_ms_hard={maxTimeoutMsHard.Value}. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.shadow.timeout_ms"));
                continue;
            }

            if (maxTimeoutMsHard is not null &&
                policy.Shadow.IsEnabled &&
                policy.Shadow.CapMs > maxTimeoutMsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxTimeoutMsHard,
                    Message: $"Call violates guardrails hard cap. shadow.cap_ms={policy.Shadow.CapMs}, max_timeout_ms_hard={maxTimeoutMsHard.Value}. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.shadow.cap_ms"));
                continue;
            }

            var maxRetryAttemptsHard = guardrails?.SafetyBudgets?.MaxRetryAttemptsHard;
            if (maxRetryAttemptsHard is not null && policy.Retry.IsEnabled && policy.Retry.MaxAttempts > maxRetryAttemptsHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxRetryAttemptsHard,
                    Message: $"Call violates guardrails hard cap. max_attempts={policy.Retry.MaxAttempts}, max_retry_attempts_hard={maxRetryAttemptsHard.Value}. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.retry.max_attempts"));
                continue;
            }

            var maxHedgesHard = guardrails?.SafetyBudgets?.MaxHedgesHard;
            if (maxHedgesHard is not null && policy.Hedge.IsEnabled && policy.Hedge.MaxHedges > maxHedgesHard.Value)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeGuardrailsMaxHedgesHard,
                    Message: $"Call violates guardrails hard cap. max_hedges={policy.Hedge.MaxHedges}, max_hedges_hard={maxHedgesHard.Value}. step_id='{step.StepId}', module_type_id='{moduleTypeId}'.",
                    Path: $"{policiesPath}.hedge.max_hedges"));
                continue;
            }

            if (policy.Gate.IsEnabled && signature.InputType != signature.OutputType)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodePipelineGatedTypeChangingStep,
                    Message: $"Type-changing pipeline steps cannot be gated. step_id='{step.StepId}', module_type_id='{moduleTypeId}', signature='{signature.InputType.Name}->{signature.OutputType.Name}'.",
                    Path: $"{policiesPath}.gate"));
                continue;
            }

            policies[i] = policy;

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

        object builder = create.MakeGenericMethod(startType).Invoke(null, [slotId, slotMaxConcurrency])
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
            var policy = policies[i];
            if (enabled)
            {
                var stepMethod = builderType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .First(static m => m is { Name: "Step", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 2);

                builder = stepMethod
                    .MakeGenericMethod(signature.ArgsType, signature.OutputType)
                    .Invoke(builder, [stepId, moduleTypeId, args, policy])!;
            }
            else
            {
                var optionalStepMethod = builderType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .First(static m => m is { Name: "OptionalStep", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 1);

                builder = optionalStepMethod
                    .MakeGenericMethod(signature.ArgsType)
                    .Invoke(builder, [stepId, moduleTypeId, args, false, policy])!;
            }

            builderType = builder.GetType();
            currentType = enabled ? signature.OutputType : currentType;
        }

        var build = builderType.GetMethod("Build", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException(builderType.FullName, "Build");

        return (ISlotPlan)build.Invoke(builder, parameters: null)!;
    }

    private static void ValidateModuleSelection(
        string flowId,
        string slotId,
        string moduleTypeId,
        ModuleSignature signature,
        ModuleCatalog catalog,
        SlotGuardrails guardrails,
        string path,
        List<PlanDiagnostic> diagnostics)
    {
        var constraints = guardrails.SelectionConstraints;
        if (constraints is null)
        {
            return;
        }

        if (!catalog.TryGetMetadata(moduleTypeId, out var metadata))
        {
            return;
        }

        var allowedKinds = constraints.AllowedKinds;
        if (allowedKinds is not null && allowedKinds.Length != 0 && !Contains(allowedKinds, metadata.Kind))
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeGuardrailsModuleNotAllowed,
                Message: $"Module kind '{metadata.Kind}' is not allowed by guardrails. flow_id='{flowId}', slot_id='{slotId}', module_type_id='{moduleTypeId}', signature='{signature.InputType.Name}->{signature.OutputType.Name}'.",
                Path: $"{path}.use"));
        }

        var allowedModuleTypes = constraints.AllowedModuleTypes;
        if (allowedModuleTypes is not null && allowedModuleTypes.Length != 0 && !Contains(allowedModuleTypes, moduleTypeId))
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeGuardrailsModuleNotAllowed,
                Message: $"Module type id '{moduleTypeId}' is not allowed by guardrails. flow_id='{flowId}', slot_id='{slotId}'.",
                Path: $"{path}.use"));
        }
    }

    private static bool Contains(string[] values, string value)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (string.Equals(values[i], value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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

    private static int ResolveSlotMaxConcurrency(int? baseMaxConcurrency, IReadOnlyList<ArtifactOverlaySlot> overlaySlots)
    {
        var current = baseMaxConcurrency;

        for (var i = 0; i < overlaySlots.Count; i++)
        {
            var v = overlaySlots[i].MaxConcurrency;
            if (v is not null)
            {
                current = v;
            }
        }

        return current ?? 0;
    }

    private static int ResolveSlotDefaultTimeoutMs(int? flowDefaultTimeoutMs, int? slotDefaultTimeoutMs, IReadOnlyList<ArtifactOverlaySlot> overlaySlots)
    {
        // Merge order: flow defaults < slot defaults < call overrides, then runtime clamps by deadline, then by guardrails hard caps.
        var current = slotDefaultTimeoutMs ?? flowDefaultTimeoutMs;

        for (var i = 0; i < overlaySlots.Count; i++)
        {
            var v = overlaySlots[i].DefaultTimeoutMs;
            if (v is not null)
            {
                current = v;
            }
        }

        return current ?? 0;
    }

    private static void ValidateBulkheadLimitKeyUsage(
        string flowId,
        string slotId,
        int slotMaxConcurrency,
        string limitKey,
        string limitKeyPath,
        Dictionary<string, SlotMaxConcurrencyForLimitKey> sharedLimitKeyMaxConcurrencyByKey,
        List<PlanDiagnostic> diagnostics)
    {
        if (slotMaxConcurrency <= 0)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodeBulkheadLimitKeyRequiresSlotMaxConcurrency,
                Message: $"bulkhead.limit_key requires the containing slot to set max_concurrency > 0. flow_id='{flowId}', slot_id='{slotId}', limit_key='{limitKey}'.",
                Path: limitKeyPath));
            return;
        }

        if (sharedLimitKeyMaxConcurrencyByKey.TryGetValue(limitKey, out var existing))
        {
            if (existing.MaxConcurrency != slotMaxConcurrency)
            {
                diagnostics.Add(new PlanDiagnostic(
                    Severity: PlanDiagnosticSeverity.Error,
                    Code: CodeBulkheadLimitKeyConflictingSlotMaxConcurrency,
                    Message: $"bulkhead.limit_key '{limitKey}' is used in multiple slots with conflicting max_concurrency. flow_id='{flowId}', slot_id='{existing.SlotId}' max_concurrency={existing.MaxConcurrency}, slot_id='{slotId}' max_concurrency={slotMaxConcurrency}.",
                    Path: limitKeyPath));
            }

            return;
        }

        sharedLimitKeyMaxConcurrencyByKey.Add(limitKey, new SlotMaxConcurrencyForLimitKey(slotId, slotMaxConcurrency));
    }

    private static JsonElement? MergeArgs(JsonElement? baseArgs, JsonElement? overrideArgs)
    {
        if (overrideArgs is null)
        {
            return baseArgs;
        }

        if (baseArgs is null)
        {
            return CanonicalizeJsonElement(overrideArgs.Value);
        }

        var baseJson = baseArgs.Value;
        var overrideJson = overrideArgs.Value;

        if (baseJson.ValueKind != JsonValueKind.Object || overrideJson.ValueKind != JsonValueKind.Object)
        {
            return CanonicalizeJsonElement(overrideJson);
        }

        return MergeObjectDeep(baseJson, overrideJson);
    }

    private static JsonElement? MergePolicies(JsonElement? basePolicies, JsonElement? overridePolicies)
    {
        if (overridePolicies is null)
        {
            return basePolicies;
        }

        if (basePolicies is null)
        {
            return CanonicalizeJsonElement(overridePolicies.Value);
        }

        var baseJson = basePolicies.Value;
        var overrideJson = overridePolicies.Value;

        if (baseJson.ValueKind != JsonValueKind.Object || overrideJson.ValueKind != JsonValueKind.Object)
        {
            return CanonicalizeJsonElement(overrideJson);
        }

        return MergeObjectDeep(baseJson, overrideJson);
    }

    private static JsonElement CanonicalizeJsonElement(JsonElement element)
    {
        if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            return element;
        }

        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
        });

        WriteCanonicalJsonElement(writer, element);
        writer.Flush();

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static void WriteCanonicalJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

                foreach (var prop in element.EnumerateObject())
                {
                    merged[prop.Name] = prop.Value;
                }

                var keys = merged.Keys.ToArray();
                Array.Sort(keys, StringComparer.Ordinal);

                writer.WriteStartObject();
                for (var i = 0; i < keys.Length; i++)
                {
                    var name = keys[i];
                    writer.WritePropertyName(name);
                    WriteCanonicalJsonElement(writer, merged[name]);
                }
                writer.WriteEndObject();
                break;
            }
            case JsonValueKind.Array:
            {
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJsonElement(writer, item);
                }
                writer.WriteEndArray();
                break;
            }
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static JsonElement MergeObject(JsonElement baseObject, JsonElement overrideObject)
    {
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var prop in baseObject.EnumerateObject())
        {
            merged[prop.Name] = prop.Value;
        }

        foreach (var prop in overrideObject.EnumerateObject())
        {
            if (merged.TryGetValue(prop.Name, out var existing) &&
                existing.ValueKind == JsonValueKind.Object &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                merged[prop.Name] = MergeObject(existing, prop.Value);
            }
            else
            {
                merged[prop.Name] = prop.Value;
            }
        }

        var keys = merged.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);

        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
        });

        writer.WriteStartObject();
        for (var i = 0; i < keys.Length; i++)
        {
            var name = keys[i];
            writer.WritePropertyName(name);
            merged[name].WriteTo(writer);
        }
        writer.WriteEndObject();
        writer.Flush();

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static JsonElement MergeObjectDeep(JsonElement baseObject, JsonElement overrideObject)
    {
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var prop in baseObject.EnumerateObject())
        {
            merged[prop.Name] = prop.Value;
        }

        foreach (var prop in overrideObject.EnumerateObject())
        {
            if (merged.TryGetValue(prop.Name, out var existing) &&
                existing.ValueKind == JsonValueKind.Object &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                merged[prop.Name] = MergeObjectDeep(existing, prop.Value);
            }
            else
            {
                merged[prop.Name] = prop.Value;
            }
        }

        var keys = merged.Keys.ToArray();
        Array.Sort(keys, StringComparer.Ordinal);

        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
        });

        writer.WriteStartObject();
        for (var i = 0; i < keys.Length; i++)
        {
            var name = keys[i];
            writer.WritePropertyName(name);
            WriteCanonicalJsonElement(writer, merged[name]);
        }
        writer.WriteEndObject();
        writer.Flush();

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static bool TryBindCallPolicy(JsonElement? element, string policiesPath, out CallPolicy policy, List<PlanDiagnostic> diagnostics)
    {
        if (element is null || element.Value.ValueKind == JsonValueKind.Null)
        {
            policy = default;
            return true;
        }

        var json = element.Value;
        if (json.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'policies' must be a JSON object.",
                Path: policiesPath));
            policy = default;
            return false;
        }

        var timeoutMs = 0;
        var gate = default(GatePolicy);
        var bulkhead = default(BulkheadPolicy);
        var memo = default(MemoPolicy);
        var retry = default(RetryPolicy);
        var hedge = default(HedgePolicy);
        var shadow = default(ShadowPolicy);

        foreach (var prop in json.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "timeout_ms":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        timeoutMs = 0;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out timeoutMs))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.timeout_ms' must be an integer.",
                            Path: $"{policiesPath}.timeout_ms"));
                        policy = default;
                        return false;
                    }

                    if (timeoutMs <= 0)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.timeout_ms' must be > 0 when set.",
                            Path: $"{policiesPath}.timeout_ms"));
                        policy = default;
                        return false;
                    }

                    break;

                case "gate":
                    if (!TryBindGate(prop.Value, $"{policiesPath}.gate", out gate, diagnostics))
                    {
                        policy = default;
                        return false;
                    }

                    break;

                case "bulkhead":
                    if (!TryBindBulkhead(prop.Value, $"{policiesPath}.bulkhead", out bulkhead, diagnostics))
                    {
                        policy = default;
                        return false;
                    }

                    break;

                case "memo":
                    if (!TryBindMemo(prop.Value, $"{policiesPath}.memo", out memo, diagnostics))
                    {
                        policy = default;
                        return false;
                    }

                    break;

                case "retry":
                    if (!TryBindRetry(prop.Value, $"{policiesPath}.retry", out retry, diagnostics))
                    {
                        policy = default;
                        return false;
                    }

                    break;

                case "hedge":
                    if (!TryBindHedge(prop.Value, $"{policiesPath}.hedge", out hedge, diagnostics))
                    {
                        policy = default;
                        return false;
                    }

                    break;

                case "shadow":
                    if (!TryBindShadow(prop.Value, $"{policiesPath}.shadow", out shadow, diagnostics))
                    {
                        policy = default;
                        return false;
                    }

                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown policies field '{prop.Name}'.",
                        Path: $"{policiesPath}.{prop.Name}"));
                    policy = default;
                    return false;
            }
        }

        policy = new CallPolicy(timeoutMs, gate, bulkhead, memo, retry, hedge, shadow);
        return true;
    }

    private static bool TryBindShadow(JsonElement element, string shadowPath, out ShadowPolicy shadow, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            shadow = default;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'shadow' must be a JSON object.",
                Path: shadowPath));
            shadow = default;
            return false;
        }

        var sampleRate = 0;
        var timeoutMs = 0;
        int? capMs = null;
        var join = ShadowJoinMode.FlowEnd;
        string? hashAttr = null;
        string? salt = null;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "sample_rate":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        sampleRate = 0;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out sampleRate))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.sample_rate' must be an integer.",
                            Path: $"{shadowPath}.sample_rate"));
                        shadow = default;
                        return false;
                    }

                    if (sampleRate < 0 || sampleRate > 100)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.sample_rate' must be in [0, 100].",
                            Path: $"{shadowPath}.sample_rate"));
                        shadow = default;
                        return false;
                    }

                    break;

                case "timeout_ms":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        timeoutMs = 0;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out timeoutMs))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.timeout_ms' must be an integer.",
                            Path: $"{shadowPath}.timeout_ms"));
                        shadow = default;
                        return false;
                    }

                    if (timeoutMs <= 0)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.timeout_ms' must be > 0 when set.",
                            Path: $"{shadowPath}.timeout_ms"));
                        shadow = default;
                        return false;
                    }

                    break;

                case "cap_ms":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        capMs = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var parsedCapMs))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.cap_ms' must be an integer.",
                            Path: $"{shadowPath}.cap_ms"));
                        shadow = default;
                        return false;
                    }

                    if (parsedCapMs <= 0)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.cap_ms' must be > 0.",
                            Path: $"{shadowPath}.cap_ms"));
                        shadow = default;
                        return false;
                    }

                    capMs = parsedCapMs;
                    break;

                case "join":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        join = ShadowJoinMode.FlowEnd;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.join' must be a string.",
                            Path: $"{shadowPath}.join"));
                        shadow = default;
                        return false;
                    }

                    var joinValue = prop.Value.GetString();
                    if (string.Equals(joinValue, "flow_end", StringComparison.Ordinal))
                    {
                        join = ShadowJoinMode.FlowEnd;
                        break;
                    }

                    if (string.Equals(joinValue, "step_end", StringComparison.Ordinal))
                    {
                        join = ShadowJoinMode.StepEnd;
                        break;
                    }

                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: "'policies.shadow.join' must be 'step_end' or 'flow_end'.",
                        Path: $"{shadowPath}.join"));
                    shadow = default;
                    return false;

                case "hash_attr":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        hashAttr = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.hash_attr' must be a string.",
                            Path: $"{shadowPath}.hash_attr"));
                        shadow = default;
                        return false;
                    }

                    hashAttr = prop.Value.GetString();
                    if (string.IsNullOrEmpty(hashAttr))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.hash_attr' must be non-empty when set.",
                            Path: $"{shadowPath}.hash_attr"));
                        shadow = default;
                        return false;
                    }

                    break;

                case "salt":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        salt = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.salt' must be a string.",
                            Path: $"{shadowPath}.salt"));
                        shadow = default;
                        return false;
                    }

                    salt = prop.Value.GetString();
                    if (string.IsNullOrEmpty(salt))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.shadow.salt' must be non-empty when set.",
                            Path: $"{shadowPath}.salt"));
                        shadow = default;
                        return false;
                    }

                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown shadow field '{prop.Name}'.",
                        Path: $"{shadowPath}.{prop.Name}"));
                    shadow = default;
                    return false;
            }
        }

        if (capMs is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "Missing required integer: 'policies.shadow.cap_ms'.",
                Path: $"{shadowPath}.cap_ms"));
            shadow = default;
            return false;
        }

        if (hashAttr is not null && salt is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'policies.shadow.salt' must be set when 'policies.shadow.hash_attr' is set.",
                Path: $"{shadowPath}.salt"));
            shadow = default;
            return false;
        }

        if (salt is not null && hashAttr is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'policies.shadow.hash_attr' must be set when 'policies.shadow.salt' is set.",
                Path: $"{shadowPath}.hash_attr"));
            shadow = default;
            return false;
        }

        shadow = hashAttr is not null
            ? new ShadowPolicy(sampleRate, timeoutMs, capMs.Value, join, hashAttr, salt!)
            : new ShadowPolicy(sampleRate, timeoutMs, capMs.Value, join);
        return true;
    }

    private static bool TryBindRetry(JsonElement element, string retryPath, out RetryPolicy retry, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            retry = default;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'retry' must be a JSON object.",
                Path: retryPath));
            retry = default;
            return false;
        }

        var maxAttempts = 0;
        var on = RetryOn.None;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "max_attempts":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        maxAttempts = 0;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out maxAttempts))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.retry.max_attempts' must be an integer.",
                            Path: $"{retryPath}.max_attempts"));
                        retry = default;
                        return false;
                    }

                    if (maxAttempts <= 0)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.retry.max_attempts' must be > 0 when set.",
                            Path: $"{retryPath}.max_attempts"));
                        retry = default;
                        return false;
                    }

                    break;

                case "on":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        on = RetryOn.None;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Array)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.retry.on' must be an array of strings.",
                            Path: $"{retryPath}.on"));
                        retry = default;
                        return false;
                    }

                    var index = 0;
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                        {
                            diagnostics.Add(new PlanDiagnostic(
                                Severity: PlanDiagnosticSeverity.Error,
                                Code: CodePoliciesBindingFailed,
                                Message: "'policies.retry.on' must be an array of strings.",
                                Path: $"{retryPath}.on[{index}]"));
                            retry = default;
                            return false;
                        }

                        var value = item.GetString();
                        if (string.IsNullOrEmpty(value))
                        {
                            diagnostics.Add(new PlanDiagnostic(
                                Severity: PlanDiagnosticSeverity.Error,
                                Code: CodePoliciesBindingFailed,
                                Message: "'policies.retry.on' cannot contain null/empty strings.",
                                Path: $"{retryPath}.on[{index}]"));
                            retry = default;
                            return false;
                        }

                        if (!TryParseRetryOn(value, out var parsed))
                        {
                            diagnostics.Add(new PlanDiagnostic(
                                Severity: PlanDiagnosticSeverity.Error,
                                Code: CodePoliciesBindingFailed,
                                Message: $"Unsupported retry outcome '{value}'. Expected one of: 'timeout', 'rejected', 'fail'.",
                                Path: $"{retryPath}.on[{index}]"));
                            retry = default;
                            return false;
                        }

                        on |= parsed;
                        index++;
                    }

                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown retry field '{prop.Name}'.",
                        Path: $"{retryPath}.{prop.Name}"));
                    retry = default;
                    return false;
            }
        }

        if (maxAttempts > 1 && on == RetryOn.None)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "Missing required non-empty array: 'policies.retry.on' when 'policies.retry.max_attempts' > 1.",
                Path: $"{retryPath}.on"));
            retry = default;
            return false;
        }

        if (maxAttempts == 0)
        {
            retry = on == RetryOn.None ? default : new RetryPolicy(maxAttempts: 1, on);
            return true;
        }

        retry = new RetryPolicy(maxAttempts, on);
        return true;
    }

    private static bool TryParseRetryOn(string value, out RetryOn on)
    {
        if (string.Equals(value, "timeout", StringComparison.OrdinalIgnoreCase))
        {
            on = RetryOn.Timeout;
            return true;
        }

        if (string.Equals(value, "rejected", StringComparison.OrdinalIgnoreCase))
        {
            on = RetryOn.Rejected;
            return true;
        }

        if (string.Equals(value, "fail", StringComparison.OrdinalIgnoreCase))
        {
            on = RetryOn.Fail;
            return true;
        }

        on = default;
        return false;
    }

    private static bool TryBindGate(JsonElement element, string gatePath, out GatePolicy gate, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            gate = default;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'gate' must be a JSON object.",
                Path: gatePath));
            gate = default;
            return false;
        }

        GateAttr[]? attrs = null;
        var rollout = GateRollout.Unset;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "attrs":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        attrs = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.attrs' must be a JSON object.",
                            Path: $"{gatePath}.attrs"));
                        gate = default;
                        return false;
                    }

                    var list = new List<GateAttr>();
                    foreach (var attr in prop.Value.EnumerateObject())
                    {
                        if (attr.Value.ValueKind != JsonValueKind.String)
                        {
                            diagnostics.Add(new PlanDiagnostic(
                                Severity: PlanDiagnosticSeverity.Error,
                                Code: CodePoliciesBindingFailed,
                                Message: "'gate.attrs' values must be strings.",
                                Path: $"{gatePath}.attrs.{attr.Name}"));
                            gate = default;
                            return false;
                        }

                        var value = attr.Value.GetString();
                        if (string.IsNullOrEmpty(value))
                        {
                            diagnostics.Add(new PlanDiagnostic(
                                Severity: PlanDiagnosticSeverity.Error,
                                Code: CodePoliciesBindingFailed,
                                Message: "'gate.attrs' values must be non-empty strings.",
                                Path: $"{gatePath}.attrs.{attr.Name}"));
                            gate = default;
                            return false;
                        }

                        list.Add(new GateAttr(attr.Name, value));
                    }

                    if (list.Count != 0)
                    {
                        attrs = list.ToArray();
                    }

                    break;

                case "rollout":
                    if (!TryBindGateRollout(prop.Value, $"{gatePath}.rollout", out rollout, diagnostics))
                    {
                        gate = default;
                        return false;
                    }

                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown gate field '{prop.Name}'.",
                        Path: $"{gatePath}.{prop.Name}"));
                    gate = default;
                    return false;
            }
        }

        gate = new GatePolicy(attrs, rollout);
        return true;
    }

    private static bool TryBindGateRollout(JsonElement element, string rolloutPath, out GateRollout rollout, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            rollout = GateRollout.Unset;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'gate.rollout' must be a JSON object.",
                Path: rolloutPath));
            rollout = GateRollout.Unset;
            return false;
        }

        int? percent = null;
        string? hashAttr = null;
        string? salt = null;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "percent":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        percent = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var p))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.rollout.percent' must be an integer in [0,100].",
                            Path: $"{rolloutPath}.percent"));
                        rollout = GateRollout.Unset;
                        return false;
                    }

                    if (p < 0 || p > 100)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.rollout.percent' must be in [0,100].",
                            Path: $"{rolloutPath}.percent"));
                        rollout = GateRollout.Unset;
                        return false;
                    }

                    percent = p;
                    break;

                case "hash_attr":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        hashAttr = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.rollout.hash_attr' must be a string.",
                            Path: $"{rolloutPath}.hash_attr"));
                        rollout = GateRollout.Unset;
                        return false;
                    }

                    hashAttr = prop.Value.GetString();
                    if (string.IsNullOrEmpty(hashAttr))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.rollout.hash_attr' must be non-empty.",
                            Path: $"{rolloutPath}.hash_attr"));
                        rollout = GateRollout.Unset;
                        return false;
                    }

                    break;

                case "salt":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        salt = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.rollout.salt' must be a string.",
                            Path: $"{rolloutPath}.salt"));
                        rollout = GateRollout.Unset;
                        return false;
                    }

                    salt = prop.Value.GetString();
                    if (string.IsNullOrEmpty(salt))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'gate.rollout.salt' must be non-empty.",
                            Path: $"{rolloutPath}.salt"));
                        rollout = GateRollout.Unset;
                        return false;
                    }

                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown gate.rollout field '{prop.Name}'.",
                        Path: $"{rolloutPath}.{prop.Name}"));
                    rollout = GateRollout.Unset;
                    return false;
            }
        }

        if (percent is null && hashAttr is null && salt is null)
        {
            rollout = GateRollout.Unset;
            return true;
        }

        if (percent is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'gate.rollout.percent' is required when 'gate.rollout' is set.",
                Path: $"{rolloutPath}.percent"));
            rollout = GateRollout.Unset;
            return false;
        }

        if (hashAttr is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'gate.rollout.hash_attr' is required when 'gate.rollout' is set.",
                Path: $"{rolloutPath}.hash_attr"));
            rollout = GateRollout.Unset;
            return false;
        }

        if (salt is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'gate.rollout.salt' is required when 'gate.rollout' is set.",
                Path: $"{rolloutPath}.salt"));
            rollout = GateRollout.Unset;
            return false;
        }

        rollout = new GateRollout(percent.Value, hashAttr, salt);
        return true;
    }

    private static bool TryBindBulkhead(JsonElement element, string bulkheadPath, out BulkheadPolicy bulkhead, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            bulkhead = default;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'bulkhead' must be a JSON object.",
                Path: bulkheadPath));
            bulkhead = default;
            return false;
        }

        string? limitKey = null;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "limit_key":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        limitKey = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'bulkhead.limit_key' must be a string.",
                            Path: $"{bulkheadPath}.limit_key"));
                        bulkhead = default;
                        return false;
                    }

                    limitKey = prop.Value.GetString();
                    if (string.IsNullOrEmpty(limitKey))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'bulkhead.limit_key' must be non-empty when set.",
                            Path: $"{bulkheadPath}.limit_key"));
                        bulkhead = default;
                        return false;
                    }

                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown bulkhead field '{prop.Name}'.",
                        Path: $"{bulkheadPath}.{prop.Name}"));
                    bulkhead = default;
                    return false;
            }
        }

        bulkhead = new BulkheadPolicy(limitKey);
        return true;
    }

    private static bool TryBindMemo(JsonElement element, string memoPath, out MemoPolicy memo, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            memo = default;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'memo' must be a JSON object.",
                Path: memoPath));
            memo = default;
            return false;
        }

        string? key = null;
        var singleflight = true;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "key":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        key = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'memo.key' must be a string.",
                            Path: $"{memoPath}.key"));
                        memo = default;
                        return false;
                    }

                    key = prop.Value.GetString();
                    if (string.IsNullOrEmpty(key))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'memo.key' must be non-empty when set.",
                            Path: $"{memoPath}.key"));
                        memo = default;
                        return false;
                    }

                    break;

                case "singleflight":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'memo.singleflight' must be a boolean.",
                            Path: $"{memoPath}.singleflight"));
                        memo = default;
                        return false;
                    }

                    singleflight = prop.Value.GetBoolean();
                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown memo field '{prop.Name}'.",
                        Path: $"{memoPath}.{prop.Name}"));
                    memo = default;
                    return false;
            }
        }

        if (key is null)
        {
            memo = default;
            return true;
        }

        memo = new MemoPolicy(key, singleflight);
        return true;
    }

    private static bool TryBindHedge(JsonElement element, string hedgePath, out HedgePolicy hedge, List<PlanDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            hedge = default;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "'hedge' must be a JSON object.",
                Path: hedgePath));
            hedge = default;
            return false;
        }

        int? delayMs = null;
        int? maxHedges = null;

        foreach (var prop in element.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "delay_ms":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        delayMs = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var parsedDelayMs))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.hedge.delay_ms' must be an integer.",
                            Path: $"{hedgePath}.delay_ms"));
                        hedge = default;
                        return false;
                    }

                    if (parsedDelayMs < 0)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.hedge.delay_ms' must be >= 0 when set.",
                            Path: $"{hedgePath}.delay_ms"));
                        hedge = default;
                        return false;
                    }

                    delayMs = parsedDelayMs;
                    break;

                case "max_hedges":
                    if (prop.Value.ValueKind == JsonValueKind.Null)
                    {
                        maxHedges = null;
                        break;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var parsedMaxHedges))
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.hedge.max_hedges' must be an integer.",
                            Path: $"{hedgePath}.max_hedges"));
                        hedge = default;
                        return false;
                    }

                    if (parsedMaxHedges <= 0)
                    {
                        diagnostics.Add(new PlanDiagnostic(
                            Severity: PlanDiagnosticSeverity.Error,
                            Code: CodePoliciesBindingFailed,
                            Message: "'policies.hedge.max_hedges' must be > 0 when set.",
                            Path: $"{hedgePath}.max_hedges"));
                        hedge = default;
                        return false;
                    }

                    maxHedges = parsedMaxHedges;
                    break;

                default:
                    diagnostics.Add(new PlanDiagnostic(
                        Severity: PlanDiagnosticSeverity.Error,
                        Code: CodePoliciesBindingFailed,
                        Message: $"Unknown hedge field '{prop.Name}'.",
                        Path: $"{hedgePath}.{prop.Name}"));
                    hedge = default;
                    return false;
            }
        }

        if (delayMs is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "Missing required integer: 'policies.hedge.delay_ms'.",
                Path: $"{hedgePath}.delay_ms"));
            hedge = default;
            return false;
        }

        if (maxHedges is null)
        {
            diagnostics.Add(new PlanDiagnostic(
                Severity: PlanDiagnosticSeverity.Error,
                Code: CodePoliciesBindingFailed,
                Message: "Missing required integer: 'policies.hedge.max_hedges'.",
                Path: $"{hedgePath}.max_hedges"));
            hedge = default;
            return false;
        }

        hedge = new HedgePolicy(delayMs.Value, maxHedges.Value);
        return true;
    }
}
