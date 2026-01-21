namespace Rockestra.Core;

public readonly struct ExecExplainEntryCaps
{
    public const int DefaultMaxSlots = 64;
    public const int DefaultMaxNodesPerSlot = 256;

    private readonly int _maxSlots;
    private readonly int _maxNodesPerSlot;

    public ExecExplainEntryCaps(int maxSlots = 0, int maxNodesPerSlot = 0)
    {
        if (maxSlots < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSlots), maxSlots, "MaxSlots must be >= 0 (0 means default).");
        }

        if (maxNodesPerSlot < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxNodesPerSlot), maxNodesPerSlot, "MaxNodesPerSlot must be >= 0 (0 means default).");
        }

        _maxSlots = maxSlots;
        _maxNodesPerSlot = maxNodesPerSlot;
    }

    public int MaxSlots => _maxSlots <= 0 ? DefaultMaxSlots : _maxSlots;

    public int MaxNodesPerSlot => _maxNodesPerSlot <= 0 ? DefaultMaxNodesPerSlot : _maxNodesPerSlot;
}

