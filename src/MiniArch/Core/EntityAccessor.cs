using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace MiniArch.Core;

/// <summary>
/// Cached entity accessor for multiple component reads/writes on the same entity.
/// Performs the entity→(archetype,row) lookup once, then all subsequent
/// <see cref="Get{T}"/> and <see cref="Has{T}"/> calls operate directly on the
/// cached location. <see cref="Get{T}"/> returns a writable reference, so
/// <c>accessor.Get&lt;T&gt;() = value</c> is the write.
/// </summary>
/// <remarks>
/// This is a <c>ref struct</c> — stack-only, cannot be boxed, stored in fields,
/// captured in lambdas, or used with async. It is an unchecked borrow of a cached
/// storage location. Discard it, and any component refs obtained from it, before
/// Create/Destroy/Add/Remove/RestoreState or any other entity-storage
/// structural change. Obtain one with <see cref="World.Access"/>.
/// </remarks>
public ref struct EntityAccessor
{
    private readonly Archetype _archetype;
    private readonly int _row;

    internal EntityAccessor(Archetype archetype, int row)
    {
        _archetype = archetype;
        _row = row;
    }

    /// <summary>
    /// Gets a reference to the component <typeparamref name="T"/> on the accessed entity.
    /// Assumes the component exists; behaviour is undefined if it does not.
    /// Use <see cref="Has{T}"/> to check existence first if uncertain.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T Get<T>() where T : unmanaged
    {
        Debug.Assert(_archetype is not null,
            "EntityAccessor was default-initialized; use World.Access() to obtain a valid accessor.");
        Debug.Assert(_archetype.TryGetComponentIndex(Component<T>.ComponentType, out _),
            $"EntityAccessor.Get<{typeof(T).Name}>(): the entity's archetype " +
            $"does not contain component {typeof(T).Name}. Verify with Has<T>() " +
            $"before calling Get<T>().");
        var offset = _archetype.OffsetOf(Component<T>.ComponentType);
        if (offset < 0) throw new IndexOutOfRangeException();
        return ref _archetype.RefAtOffset<T>(offset, _row);
    }

    /// <summary>
    /// Returns whether the accessed entity has the component <typeparamref name="T"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has<T>() where T : unmanaged
    {
        return _archetype.OffsetOf(Component<T>.ComponentType) >= 0;
    }
}
