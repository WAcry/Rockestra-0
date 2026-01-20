namespace Rockestra.Core;

public enum AttemptKind : byte
{
    Initial = 0,
    Retry = 1,
    Hedge = 2,
}

public readonly struct AttemptStarted
{
    public AttemptStarted(
        string? flowId,
        string slotId,
        string? callId,
        string? stepId,
        string moduleTypeId,
        int attemptOrdinal,
        AttemptKind attemptKind)
    {
        FlowId = flowId;
        SlotId = slotId;
        CallId = callId;
        StepId = stepId;
        ModuleTypeId = moduleTypeId;
        AttemptOrdinal = attemptOrdinal;
        AttemptKind = attemptKind;
    }

    public string? FlowId { get; }

    public string SlotId { get; }

    public string? CallId { get; }

    public string? StepId { get; }

    public string ModuleTypeId { get; }

    public int AttemptOrdinal { get; }

    public AttemptKind AttemptKind { get; }
}

public readonly struct AttemptCompleted
{
    public AttemptCompleted(
        string? flowId,
        string slotId,
        string? callId,
        string? stepId,
        string moduleTypeId,
        int attemptOrdinal,
        AttemptKind attemptKind,
        OutcomeKind outcomeKind,
        string outcomeCode)
    {
        FlowId = flowId;
        SlotId = slotId;
        CallId = callId;
        StepId = stepId;
        ModuleTypeId = moduleTypeId;
        AttemptOrdinal = attemptOrdinal;
        AttemptKind = attemptKind;
        OutcomeKind = outcomeKind;
        OutcomeCode = outcomeCode;
    }

    public string? FlowId { get; }

    public string SlotId { get; }

    public string? CallId { get; }

    public string? StepId { get; }

    public string ModuleTypeId { get; }

    public int AttemptOrdinal { get; }

    public AttemptKind AttemptKind { get; }

    public OutcomeKind OutcomeKind { get; }

    public string OutcomeCode { get; }
}

public readonly struct WinnerChosen
{
    public WinnerChosen(
        string? flowId,
        string slotId,
        string? callId,
        string? stepId,
        string moduleTypeId,
        int winnerAttemptOrdinal)
    {
        FlowId = flowId;
        SlotId = slotId;
        CallId = callId;
        StepId = stepId;
        ModuleTypeId = moduleTypeId;
        WinnerAttemptOrdinal = winnerAttemptOrdinal;
    }

    public string? FlowId { get; }

    public string SlotId { get; }

    public string? CallId { get; }

    public string? StepId { get; }

    public string ModuleTypeId { get; }

    public int WinnerAttemptOrdinal { get; }
}

public readonly struct HedgeTriggered
{
    public HedgeTriggered(
        string? flowId,
        string slotId,
        string? callId,
        string? stepId,
        string moduleTypeId,
        int attemptOrdinal,
        int delayMs)
    {
        FlowId = flowId;
        SlotId = slotId;
        CallId = callId;
        StepId = stepId;
        ModuleTypeId = moduleTypeId;
        AttemptOrdinal = attemptOrdinal;
        DelayMs = delayMs;
    }

    public string? FlowId { get; }

    public string SlotId { get; }

    public string? CallId { get; }

    public string? StepId { get; }

    public string ModuleTypeId { get; }

    public int AttemptOrdinal { get; }

    public int DelayMs { get; }
}

