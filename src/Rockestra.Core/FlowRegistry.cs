using System.Collections.Frozen;

namespace Rockestra.Core;

public sealed class FlowRegistry
{
    private static readonly FrozenSet<string> s_emptyDeclaredSlotIds = Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal);

    private readonly FrozenDictionary<string, FlowRegistration> _flows;

    internal FlowRegistry(FrozenDictionary<string, FlowRegistration> flows)
    {
        _flows = flows;
    }

    public IEnumerable<string> FlowIds => _flows.Keys;

    public bool Contains(string flowId)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        return _flows.ContainsKey(flowId);
    }

    public bool TryGetDeclaredSlotIds(string flowId, out IReadOnlySet<string> declaredSlotIds)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);

        if (!_flows.TryGetValue(flowId, out var flow))
        {
            declaredSlotIds = s_emptyDeclaredSlotIds;
            return false;
        }

        declaredSlotIds = flow.DeclaredSlotIds;
        return true;
    }

    public Func<BlueprintContext, ValueTask<Outcome<TOut>>> Get<TOut>(string flowId)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);

        if (!_flows.TryGetValue(flowId, out var flow))
        {
            throw new KeyNotFoundException($"Flow id '{flowId}' is not registered.");
        }

        if (flow.Blueprint is Func<BlueprintContext, ValueTask<Outcome<TOut>>> typed)
        {
            return typed;
        }

        throw new InvalidOperationException($"Flow id '{flowId}' is registered with a different output type.");
    }

    internal sealed class FlowRegistration
    {
        public FlowRegistration(Delegate blueprint, FrozenSet<string> declaredSlotIds)
        {
            ArgumentNullException.ThrowIfNull(blueprint);
            ArgumentNullException.ThrowIfNull(declaredSlotIds);

            Blueprint = blueprint;
            DeclaredSlotIds = declaredSlotIds;
        }

        public Delegate Blueprint { get; }

        public FrozenSet<string> DeclaredSlotIds { get; }
    }
}

public sealed class FlowRegistryBuilder
{
    private Dictionary<string, FlowRegistry.FlowRegistration>? _flows = new(StringComparer.Ordinal);

    public FlowRegistryBuilder Add<TOut>(
        string flowId,
        Func<BlueprintContext, ValueTask<Outcome<TOut>>> blueprint)
    {
        return Add(flowId, declaredSlotIds: [], blueprint);
    }

    public FlowRegistryBuilder Flow<TOut>(
        string flowId,
        Func<BlueprintContext, ValueTask<Outcome<TOut>>> blueprint)
        => Add(flowId, blueprint);

    public FlowRegistryBuilder Add<TOut>(
        string flowId,
        IReadOnlyCollection<string> declaredSlotIds,
        Func<BlueprintContext, ValueTask<Outcome<TOut>>> blueprint)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentNullException.ThrowIfNull(declaredSlotIds);
        ArgumentNullException.ThrowIfNull(blueprint);

        var flows = _flows ?? throw new InvalidOperationException("This builder has already been built.");

        foreach (var slotId in declaredSlotIds)
        {
            if (string.IsNullOrEmpty(slotId))
            {
                throw new ArgumentException("Declared slot ids must not contain null or empty values.", nameof(declaredSlotIds));
            }
        }

        var slotIds = declaredSlotIds.Count == 0
            ? Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal)
            : declaredSlotIds.ToFrozenSet(StringComparer.Ordinal);

        if (!flows.TryAdd(flowId, new FlowRegistry.FlowRegistration(blueprint, slotIds)))
        {
            throw new InvalidOperationException($"Flow id '{flowId}' is already registered.");
        }

        return this;
    }

    public FlowRegistryBuilder Flow<TOut>(
        string flowId,
        IReadOnlyCollection<string> declaredSlotIds,
        Func<BlueprintContext, ValueTask<Outcome<TOut>>> blueprint)
        => Add(flowId, declaredSlotIds, blueprint);

    public FlowRegistry Build()
    {
        var flows = _flows ?? throw new InvalidOperationException("This builder has already been built.");
        _flows = null;
        return new FlowRegistry(flows.ToFrozenDictionary(StringComparer.Ordinal));
    }
}
