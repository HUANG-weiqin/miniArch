namespace MiniArch;

/// <summary>
/// Snapshot of a single archetype's state.
/// </summary>
public readonly struct ArchetypeStats
{
    /// <summary>Number of entities stored in this archetype.</summary>
    public int EntityCount { get; }

    /// <summary>Current allocated capacity (entities).</summary>
    public int Capacity { get; }

    /// <summary>Component types that define this archetype's signature.</summary>
    public IReadOnlyList<Type> ComponentTypes { get; }

    internal ArchetypeStats(int entityCount, int capacity, IReadOnlyList<Type> componentTypes)
    {
        EntityCount = entityCount;
        Capacity = capacity;
        ComponentTypes = componentTypes;
    }
}
