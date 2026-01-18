using System.Collections.Frozen;

namespace Rockestra.Core;

public sealed class FlowRegistry
{
    private readonly FrozenDictionary<string, Delegate> _flows;

    internal FlowRegistry(FrozenDictionary<string, Delegate> flows)
    {
        _flows = flows;
    }

    public Func<BlueprintContext, ValueTask<Outcome<TOut>>> Get<TOut>(string flowId)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);

        if (!_flows.TryGetValue(flowId, out var flow))
        {
            throw new KeyNotFoundException($"Flow id '{flowId}' is not registered.");
        }

        if (flow is Func<BlueprintContext, ValueTask<Outcome<TOut>>> typed)
        {
            return typed;
        }

        throw new InvalidOperationException($"Flow id '{flowId}' is registered with a different output type.");
    }
}

public sealed class FlowRegistryBuilder
{
    private Dictionary<string, Delegate>? _flows = new(StringComparer.Ordinal);

    public FlowRegistryBuilder Add<TOut>(
        string flowId,
        Func<BlueprintContext, ValueTask<Outcome<TOut>>> blueprint)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentNullException.ThrowIfNull(blueprint);

        var flows = _flows ?? throw new InvalidOperationException("This builder has already been built.");

        if (!flows.TryAdd(flowId, blueprint))
        {
            throw new InvalidOperationException($"Flow id '{flowId}' is already registered.");
        }

        return this;
    }

    public FlowRegistryBuilder Flow<TOut>(
        string flowId,
        Func<BlueprintContext, ValueTask<Outcome<TOut>>> blueprint)
        => Add(flowId, blueprint);

    public FlowRegistry Build()
    {
        var flows = _flows ?? throw new InvalidOperationException("This builder has already been built.");
        _flows = null;
        return new FlowRegistry(flows.ToFrozenDictionary(StringComparer.Ordinal));
    }
}
