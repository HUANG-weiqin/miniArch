using System.Runtime.CompilerServices;

namespace MiniArch;

/// <summary>
/// Dense membership set of entity generations shared by the watches.
/// <c>versions[id]</c> holds the member's <see cref="Entity.Version"/> and 0 means absent,
/// which is safe because live versions start at 1. The member list drives
/// <see cref="Clear"/>, so a reset touches only the previous members.
/// </summary>
internal struct EntityVersionSet
{
    private int[] _versions;
    private Entity[] _members;
    private int _count;

    public EntityVersionSet()
    {
        _versions = [];
        _members = [];
    }

    internal readonly ReadOnlySpan<Entity> Members => _members.AsSpan(0, _count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly bool Contains(Entity entity) =>
        (uint)entity.Id < (uint)_versions.Length && _versions[entity.Id] == entity.Version;

    internal void Clear()
    {
        for (var i = 0; i < _count; i++)
            _versions[_members[i].Id] = 0;
        _count = 0;
    }

    /// <summary>Adds <paramref name="entity"/>, whose id must not already be a member.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(Entity entity)
    {
        var id = entity.Id;
        if ((uint)id >= (uint)_versions.Length)
            Array.Resize(ref _versions, Math.Max(id + 1, _versions.Length * 2));
        if (_count == _members.Length)
            Array.Resize(ref _members, Math.Max(_count + 1, _members.Length * 2));

        // List the member before writing its version so Clear covers every written id.
        _members[_count++] = entity;
        _versions[id] = entity.Version;
    }
}
