using System.Collections.Frozen;

namespace Rockestra.Core;

public sealed class PlanInstance : ISlotPlanProvider
{
    private static readonly FrozenDictionary<string, FrozenDictionary<string, ISlotPlan>> s_empty =
        new Dictionary<string, FrozenDictionary<string, ISlotPlan>>(StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);

    private readonly FrozenDictionary<string, FrozenDictionary<string, ISlotPlan>> _plans;

    internal PlanInstance(PlanMetadata metadata, FrozenDictionary<string, FrozenDictionary<string, ISlotPlan>> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ValidateMetadata(metadata);
        Metadata = metadata;
        _plans = plans;
    }

    public static PlanInstance Empty { get; } = new(PlanMetadata.Empty, s_empty);

    public PlanMetadata Metadata { get; }

    public ISlotPlan Get(string flowId, string slotId)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentException.ThrowIfNullOrEmpty(slotId);

        if (!_plans.TryGetValue(flowId, out var slots) || !slots.TryGetValue(slotId, out var plan))
        {
            throw new KeyNotFoundException($"Slot plan not found. flow_id='{flowId}', slot_id='{slotId}'.");
        }

        return plan;
    }

    private static void ValidateMetadata(PlanMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata.PlanId, $"{nameof(metadata)}.{nameof(PlanMetadata.PlanId)}");
        ArgumentNullException.ThrowIfNull(metadata.ArtifactHash, $"{nameof(metadata)}.{nameof(PlanMetadata.ArtifactHash)}");
        ArgumentNullException.ThrowIfNull(metadata.BlueprintVersion, $"{nameof(metadata)}.{nameof(PlanMetadata.BlueprintVersion)}");
        ArgumentNullException.ThrowIfNull(metadata.EngineVersion, $"{nameof(metadata)}.{nameof(PlanMetadata.EngineVersion)}");

        if (metadata.PlanId.Length == 0)
        {
            throw new ArgumentException("PlanId must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.PlanId)}");
        }

        if (metadata.ArtifactHash.Length == 0)
        {
            throw new ArgumentException("ArtifactHash must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.ArtifactHash)}");
        }

        if (metadata.BlueprintVersion.Length == 0)
        {
            throw new ArgumentException("BlueprintVersion must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.BlueprintVersion)}");
        }

        if (metadata.EngineVersion.Length == 0)
        {
            throw new ArgumentException("EngineVersion must not be empty.", $"{nameof(metadata)}.{nameof(PlanMetadata.EngineVersion)}");
        }
    }
}

public sealed class PlanInstanceBuilder
{
    private Dictionary<string, Dictionary<string, ISlotPlan>>? _plans = new(StringComparer.Ordinal);

    public PlanInstanceBuilder Add(string flowId, ISlotPlan slotPlan)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentNullException.ThrowIfNull(slotPlan);

        var plans = _plans ?? throw new InvalidOperationException("This builder has already been built.");

        if (!plans.TryGetValue(flowId, out var slots))
        {
            slots = new Dictionary<string, ISlotPlan>(StringComparer.Ordinal);
            plans.Add(flowId, slots);
        }

        if (!slots.TryAdd(slotPlan.SlotId, slotPlan))
        {
            throw new InvalidOperationException(
                $"Slot plan is already registered. flow_id='{flowId}', slot_id='{slotPlan.SlotId}'.");
        }

        return this;
    }

    public PlanInstance Build()
        => Build(PlanMetadata.Empty);

    public PlanInstance Build(PlanMetadata metadata)
    {
        var plans = _plans ?? throw new InvalidOperationException("This builder has already been built.");
        _plans = null;

        var frozen = plans.ToFrozenDictionary(
            static kvp => kvp.Key,
            static kvp => kvp.Value.ToFrozenDictionary(StringComparer.Ordinal),
            StringComparer.Ordinal);

        return new PlanInstance(metadata, frozen);
    }
}
