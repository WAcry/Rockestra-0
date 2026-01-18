namespace Rockestra.Core;

public enum OutcomeKind : byte
{
    Unset = 0,
    Ok = 1,
    Fallback = 2,
    Skipped = 3,
    Canceled = 4,
    Timeout = 5,
    Rejected = 6,
    Fail = 7,
}

