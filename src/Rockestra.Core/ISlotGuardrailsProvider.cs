namespace Rockestra.Core;

public interface ISlotGuardrailsProvider
{
    SlotGuardrails? Get(string flowId, string slotId);
}

