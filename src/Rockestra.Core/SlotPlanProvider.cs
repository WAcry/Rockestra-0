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
