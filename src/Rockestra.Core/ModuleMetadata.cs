namespace Rockestra.Core;

public readonly struct ModuleMetadata
{
    public ModuleMetadata(string kind, ModuleSemantics semantics, ModuleLifetime lifetime)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);

        if (semantics == ModuleSemantics.Unset)
        {
            throw new ArgumentOutOfRangeException(nameof(semantics), "Module semantics must be explicitly specified.");
        }

        if (lifetime == ModuleLifetime.Unset)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Module lifetime must be explicitly specified.");
        }

        Kind = kind;
        Semantics = semantics;
        Lifetime = lifetime;
    }

    public string Kind { get; }

    public ModuleSemantics Semantics { get; }

    public ModuleLifetime Lifetime { get; }
}

