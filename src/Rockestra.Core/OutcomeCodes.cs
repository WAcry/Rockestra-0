namespace Rockestra.Core;

public static class OutcomeCodes
{
    public const string Canceled = "canceled";
    public const string DeadlineExceeded = "deadline_exceeded";
    public const string DeadlineTimeout = "deadline_timeout";
    public const string Disabled = "disabled";
    public const string GateOut = "gate_out";
    public const string Rejected = "rejected";
    public const string Skipped = "skipped";
    public const string Timeout = "timeout";

    public const string BulkheadRejected = "bulkhead_rejected";

    public const string ShadowBudgetExceeded = "shadow_budget_exceeded";
    public const string ShadowDeferred = "shadow_deferred";
    public const string ShadowNotSampled = "shadow_not_sampled";
}
