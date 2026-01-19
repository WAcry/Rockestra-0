using System.Threading;

namespace Rockestra.Core;

public sealed class PlanManager : ISlotPlanProvider
{
    private PlanInstance _active;

    public PlanManager(PlanInstance? initialPlan = null)
    {
        _active = initialPlan ?? PlanInstance.Empty;
    }

    public PlanInstance Active => Volatile.Read(ref _active);

    public PlanInstance Activate(PlanInstance plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Interlocked.Exchange(ref _active, plan);
    }

    public bool TryActivate(PlanInstance? plan)
    {
        if (plan is null)
        {
            return false;
        }

        _ = Activate(plan);
        return true;
    }

    public ISlotPlan Get(string flowId, string slotId) => Active.Get(flowId, slotId);
}

