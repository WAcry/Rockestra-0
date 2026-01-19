using System.Collections.Frozen;

namespace Rockestra.Core;

public interface ISlotPlan
{
    string SlotId { get; }
    SlotKind Kind { get; }
}

public interface ISlotPlanProvider
{
    ISlotPlan Get(string flowId, string slotId);
}

public sealed class SlotPlanProvider : ISlotPlanProvider
{
    private readonly FrozenDictionary<string, FrozenDictionary<string, ISlotPlan>> _plans;

    internal SlotPlanProvider(FrozenDictionary<string, FrozenDictionary<string, ISlotPlan>> plans)
    {
        _plans = plans;
    }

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
}

public sealed class SlotPlanProviderBuilder
{
    private Dictionary<string, Dictionary<string, ISlotPlan>>? _plans = new(StringComparer.Ordinal);

    public SlotPlanProviderBuilder Add(string flowId, ISlotPlan slotPlan)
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

    public SlotPlanProvider Build()
    {
        var plans = _plans ?? throw new InvalidOperationException("This builder has already been built.");
        _plans = null;

        var frozen = plans.ToFrozenDictionary(
            static kvp => kvp.Key,
            static kvp => kvp.Value.ToFrozenDictionary(StringComparer.Ordinal),
            StringComparer.Ordinal);

        return new SlotPlanProvider(frozen);
    }
}
