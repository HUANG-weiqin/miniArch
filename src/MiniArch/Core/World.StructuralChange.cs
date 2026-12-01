using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using MiniArch.Core;

namespace MiniArch;

public sealed partial class World
{
    /// <summary>
    /// Adds component <typeparamref name="T"/> to the entity.
    /// Throws if the entity already has a component of this type.
    /// </summary>
    public void Add<T>(Entity entity, T component) where T : unmanaged
    {
        AssertNotDisposed();
        BeginStructChange();
#if DEBUG
        try
        {
#endif
        ApplyTypedAdd(entity, GetComponentType<T>(), in component);
#if DEBUG
        }
        finally
        {
            EndStructChange();
        }
#else
        EndStructChange();
#endif
    }

    /// <summary>
    /// Sets the value of an existing component. Throws if the entity does not have it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The entity does not have a component of type <typeparamref name="T"/>.</exception>
    public void Set<T>(Entity entity, T component) where T : unmanaged
    {
        AssertNotDisposed();
        var record = RequireLocation(entity);
        var archetype = record.Archetype!;
        if (!archetype.TryGetComponentIndex(GetComponentType<T>(), out var componentIndex))
            ThrowComponentNotFound<T>(entity);

        archetype.GetComponentRefAt<T>(componentIndex, record.RowIndex) = component;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowComponentNotFound<T>(Entity entity)
    {
        throw new InvalidOperationException(
            $"Entity {entity} does not have component {typeof(T).Name}.");
    }

    /// <summary>
    /// Removes a component from an entity.
    /// </summary>
    /// <remarks>
    /// If the entity does not have the component, this method silently returns
    /// without throwing. Use <see cref="World.Has{T}"/> to check existence first.
    /// </remarks>
    public void Remove<T>(Entity entity) where T : unmanaged
    {
        AssertNotDisposed();
        BeginStructChange();
#if DEBUG
        try
        {
#endif
        var componentType = GetComponentType<T>();
        RemoveComponent(entity, componentType);
#if DEBUG
        }
        finally
        {
            EndStructChange();
        }
#else
        EndStructChange();
#endif
    }

    /// <summary>
    /// Moves a live entity across a one-component edge to <paramref name="destination"/>:
    /// copies the columns both archetypes share, swap-removes the source row and
    /// points the record at the new row, which it returns. <paramref name="extraColumn"/>
    /// is the added component's column in the destination, or the removed one's in
    /// the source (see <see cref="Archetype.CopyRowAcrossEdge"/>). The caller writes
    /// any column the destination adds. Nothing here can fail once the destination
    /// row exists, so there is no rollback path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MoveEntity(Entity entity, EntityRecord sourceInfo, Archetype destination, int extraColumn, bool isAdd)
    {
        var source = sourceInfo.Archetype!;
        var row = destination.AddEntity(entity);
        destination.CopyRowAcrossEdge(source, sourceInfo.RowIndex, row, extraColumn, isAdd);

        source.RemoveAt(sourceInfo.RowIndex, _records);

        ref var record = ref _records[entity.Id];
        record.Archetype = destination;
        record.RowIndex = row;
        return row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyTypedAdd<T>(Entity entity, ComponentType componentType, in T component) where T : unmanaged
    {
        var info = RequireLocation(entity);
        ApplyTypedAdd(entity, info, componentType, in component);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ApplyTypedAdd<T>(Entity entity, EntityRecord info, ComponentType componentType, in T component) where T : unmanaged
    {
        var archetype = info.Archetype!;
        if (archetype.TryGetComponentIndex(componentType, out _))
            ThrowAlreadyHasComponent(entity, componentType);

        var destination = GetOrCreateAddDestination(archetype, componentType);
        var column = destination.GetComponentIndex(componentType);
        var row = MoveEntity(entity, info, destination, column, isAdd: true);
        destination.SetComponentAtTyped(column, row, in component);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowAlreadyHasComponent(Entity entity, ComponentType componentType)
    {
        throw new InvalidOperationException(
            $"Entity {entity} already has component type {componentType.Value}. " +
            "Use Set<T> to overwrite, or remove the component first.");
    }

    // Raw-byte Add for ReplayCore. It stays out of line: inlined into the replay
    // loop it uses up the inline budget and leaves the record and column
    // helpers as calls.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal unsafe void ApplyRawAdd(
        Entity entity, EntityRecord info, ComponentType componentType, byte* source, int available)
    {
        var archetype = info.Archetype!;
        if (archetype.TryGetComponentIndex(componentType, out _))
        {
            throw new InvalidOperationException(
                $"Replay Add: entity {entity} already has component type {componentType.Value}. " +
                "The delta is invalid — use Set for overwrites, not Add.");
        }

        var destination = GetOrCreateAddDestination(archetype, componentType);
        var column = destination.GetComponentIndex(componentType);
        var size = destination._elementSizes[column];
        if (size > available)
            ThrowReplayDataPastEnd(componentType, size, available);
        var row = MoveEntity(entity, info, destination, column, isAdd: true);
        destination.WriteComponentRaw(column, row, source);
    }

    // Replay copies a component's full size from the delta. An unvalidated
    // delta can declare less data than that; the copy must still stay inside
    // the delta (a reused buffer holds stale bytes past it, an exact one ends).
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowReplayDataPastEnd(ComponentType componentType, int size, int available) =>
        throw new InvalidOperationException(
            $"Replay failed: component type id {componentType.Value} needs {size} bytes of data, " +
            $"but only {available} remain in the delta. Call FrameDelta.Validate() before Replay().");

    // Replay's raw Set writes in place (ReplayCore); this is its missing-column throw.
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowReplaySetMissingComponent(Entity entity, ComponentType componentType) =>
        throw new InvalidOperationException(
            $"Entity {entity} does not have component type {componentType.Value}.");

    // Edge-cache hit stays inline; the first transition per edge creates the
    // destination archetype out of line.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Archetype GetOrCreateAddDestination(Archetype source, ComponentType componentType) =>
        source.TryGetAddDestination(componentType, out var destination)
            ? destination!
            : CreateAddDestination(source, componentType);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Archetype CreateAddDestination(Archetype source, ComponentType componentType)
    {
        var destination = GetOrCreateArchetype(source.Signature.Add(componentType));
        source.CacheEdge(componentType, destination);
        return destination;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Archetype CreateRemoveDestination(Archetype source, ComponentType componentType)
    {
        var destination = GetOrCreateArchetype(source.Signature.Remove(componentType));
        destination.CacheEdge(componentType, source);
        return destination;
    }

    internal void RemoveComponent(Entity entity, ComponentType componentType)
    {
        var info = RequireLocation(entity);
        RemoveComponent(entity, info, componentType);
    }

    internal void RemoveComponent(Entity entity, EntityRecord info, ComponentType componentType)
    {
        var archetype = info.Archetype!;
        if (!archetype.TryGetComponentIndex(componentType, out var removedColumn))
            return;

        if (!archetype.TryGetRemoveDestination(componentType, out var destination))
            destination = CreateRemoveDestination(archetype, componentType);

        MoveEntity(entity, info, destination!, removedColumn, isAdd: false);
    }
}
