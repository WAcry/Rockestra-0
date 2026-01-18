namespace Rockestra.Core;

public enum ModuleSemantics : byte
{
    Unset = 0,
    Idempotent = 1,
    AtMostOnce = 2,
}

