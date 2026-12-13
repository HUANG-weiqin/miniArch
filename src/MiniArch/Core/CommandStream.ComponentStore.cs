using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniArch.Core;

public sealed partial class CommandStream
{
    /// <summary>
    /// Record-path probe data for <typeparamref name="T"/>, computed once by the
    /// static constructor: <c>HasEntityFields</c> (also true when the
    /// layout cannot be resolved, so the consume-time scan reports the layout
    /// error) and the Entity field <c>Offsets</c>. Generic so the probe
    /// reads a static readonly field the JIT can fold; the constructor never throws.
    /// </summary>
    private static class FieldKinds<T> where T : unmanaged
    {
        internal static readonly bool HasEntityFields;
        internal static readonly int[] Offsets;

        static FieldKinds()
        {
            try
            {
                Offsets = EntityFieldResolver.GetOffsets(Component<T>.ComponentType).ToArray();
                HasEntityFields = Offsets.Length > 0;
            }
            catch (InvalidOperationException)
            {
                // Unresolvable layout: conservative —probe (force the frame scan),
                // and let the consume-time scan throw the layout error at its
                // original timing (before any world/allocator mutation).
                Offsets = [];
                HasEntityFields = true;
            }
        }
    }

    // ── Internal types ────────────────────────────────────────────────

    private const byte KindAdd = 0;
    private const byte KindSet = 1;
    private const byte KindRemove = 2;

    private abstract class ComponentStore
    {
        public abstract bool HasCommands { get; }
        public abstract int ComponentDeltaCapacityHint { get; }
        public abstract void PreflightValidate(World world, int[] generations, byte[] presence, int epoch);
        public abstract void PreflightEmbeddedPlaceholders(CommandStream stream);
        public abstract bool ApplyToWorld(World world);
        public abstract void EmitToDelta(FrameDelta delta);
        public abstract bool Prune(World world);
        public abstract void Clear();
        public abstract void ReplacePlaceholders(ReadOnlySpan<Entity> resolveMap);
        public abstract void OverlayEntityEntries(Entity entity, CommandStream stream, int batchIdx);
    }

    private struct StoreEntry<T> where T : unmanaged
    {
        public Entity Entity;
        public byte Kind;
        public T Value;
    }

    private sealed class ComponentStore<T> : ComponentStore where T : unmanaged
    {
        private const int ComponentDeltaHeaderCapacityHint = 8;

        private StoreEntry<T>[] _entries = [];
        private int _count;

        public override bool HasCommands => _count > 0;
        public override int ComponentDeltaCapacityHint
        {
            get
            {
                var estimate = _count * (Unsafe.SizeOf<T>() + (long)ComponentDeltaHeaderCapacityHint);
                return estimate >= int.MaxValue ? int.MaxValue : (int)estimate;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(Entity entity, in T value, byte kind)
        {
            var count = _count;
            ArrayGrowth.EnsureLength(ref _entries, count + 1, 256);
            ref var entry = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_entries), count);
            entry.Entity = entity;
            entry.Kind = kind;
            entry.Value = value;
            _count = count + 1;
        }

        public override void Clear()
        {
            _count = 0;
            ResetOverlay();
        }

        // The usual case is a fully live prefix. Compact only after a hole.
        public override bool Prune(World world)
        {
            var entries = _entries;
            var count = _count;
            var write = 0;
            while (write < count && world.IsAlive(entries[write].Entity)) write++;
            for (var read = write + 1; read < count; read++)
                if (world.IsAlive(entries[read].Entity))
                    entries[write++] = entries[read];
            if (write != count) ResetOverlay();
            _count = write;
            return write != 0;
        }

        public override void PreflightValidate(World world, int[] generations, byte[] presence, int epoch)
        {
            var count = _count;
            var compType = Component<T>.ComponentType;
            ref var entriesRef = ref MemoryMarshal.GetArrayDataReference(_entries);

            // Leading Sets cannot change presence. Avoid touching per-id
            // scratch until the first structural operation of this type.
            var i = 0;
            Archetype? last = null;
            for (; i < count; i++)
            {
                ref var entry = ref Unsafe.Add(ref entriesRef, i);
                if (entry.Kind != KindSet) break;
                var arch = world.GetRecordFast(entry.Entity).Archetype!;
                if (arch != last && !arch.TryGetComponentIndex(compType, out _))
                    throw new InvalidOperationException(
                        $"Entity {entry.Entity} does not have component {typeof(T).Name}.");
                last = arch;
            }
            for (; i < count; i++)
            {
                ref var entry = ref Unsafe.Add(ref entriesRef, i);
                var entityId = entry.Entity.Id;
                Debug.Assert((uint)entityId < (uint)generations.Length,
                    $"Preflight entity id {entityId} is outside scratch capacity {generations.Length}.");

                if (generations[entityId] != epoch)
                {
                    var record = world.GetRecordFast(entry.Entity);
                    generations[entityId] = epoch;
                    presence[entityId] = record.Archetype!.TryGetComponentIndex(compType, out _)
                        ? (byte)1
                        : (byte)0;
                }

                var isPresent = presence[entityId] != 0;
                if (entry.Kind == KindAdd)
                {
                    if (isPresent)
                    {
                        throw new InvalidOperationException(
                            $"Entity {entry.Entity} already has component type {compType.Value}. " +
                            "Use Set<T> to overwrite, or remove the component first.");
                    }
                    presence[entityId] = 1;
                }
                else if (entry.Kind == KindSet)
                {
                    if (!isPresent)
                        throw new InvalidOperationException(
                            $"Entity {entry.Entity} does not have component {typeof(T).Name}.");
                }
                else
                {
                    // Remove is intentionally idempotent: missing components are
                    // a no-op in World.Remove<T> and CommandStream preserves it.
                    presence[entityId] = 0;
                }
            }
        }

        // Lookup and apply in one pass. A structural command can move other
        // rows or grow a column, so never carry a location across commands.
        public override bool ApplyToWorld(World world)
        {
            var count = _count;
            var type = Component<T>.ComponentType;
            var entries = _entries;
            var start = count > 1 && entries[0].Kind != KindSet
                ? MoveWholeArchetypes(world, type) : 0;
            var applied = start != 0;
            Archetype? last = null;
            var column = -1;
            ref var target = ref Unsafe.NullRef<T>();
            for (var i = start; i < count; i++)
            {
                ref var entry = ref entries[i];
                if (entry.Kind != KindSet)
                {
                    last = null;
                    if (entry.Kind == KindAdd)
                        applied |= ApplyAdd(world, entry.Entity, in entry.Value);
                    else
                        applied |= ApplyRemove(world, entry.Entity);
                    continue;
                }
                if (!world.TryGetLocation(entry.Entity, out var record)) continue;
                applied = true;

                var arch = record.Archetype!;
                if (arch != last)
                {
                    last = arch;
                    if (!arch.TryGetComponentIndex(type, out column))
                        throw new InvalidOperationException(
                            $"Entity {entry.Entity} does not have component {typeof(T).Name}.");
                    if (!arch.IsChunked) target = ref arch.GetFlatComponentRef<T>(column);
                }
                if (!arch.IsChunked)
                    Unsafe.Add(ref target, record.RowIndex) = entry.Value;
                else
                    arch.SetComponentAtTyped(column, record.RowIndex, in entry.Value);
            }
            return applied;
        }

        // Consume whole flat archetypes in physical order, without reordering
        // commands. Stop at the first unproven run: no repeated suffix scans,
        // growth or changes to the failure point of the scalar loop.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int MoveWholeArchetypes(World world, ComponentType type)
        {
            var entries = _entries.AsSpan(0, _count);
            while (entries.Length > 1)
            {
                var kind = entries[0].Kind;
                if (kind == KindSet || !world.TryGetLocation(entries[0].Entity, out var first)) break;
                var source = first.Archetype!;
                if (first.RowIndex != 0 || source.IsChunked || source.EntityCount > entries.Length) break;
                var add = kind == KindAdd;
                Archetype? destination;
                if (add) source.TryGetAddDestination(type, out destination);
                else source.TryGetRemoveDestination(type, out destination);
                if (destination is null || destination.IsChunked ||
                    destination.Capacity - destination.EntityCount < source.EntityCount) break;

                var rows = source.GetChunkEntities(0);
                for (var i = 0; i < rows.Length; i++)
                    if (entries[i].Kind != kind || entries[i].Entity != rows[i])
                        return _count - entries.Length;

                // The handles (including versions) match exactly. Scalar moves
                // would append in this order and leave no source survivors.
                world.BeginStructChange();
                var start = destination.EntityCount;
                foreach (var e in rows) world.PlaceEntityInArchetype(e, destination);
                var extra = (add ? destination : source).GetComponentIndexFast(type);
                destination.CopyRowsAcrossEdge(source, 0, start, extra, add, rows.Length);
                if (add)
                {
                    var values = destination.GetChunkComponentSpan<T>(0, extra)[start..];
                    for (var i = 0; i < values.Length; i++) values[i] = entries[i].Value;
                }
                source.ResetCount();
                world.EndStructChange();
                entries = entries[rows.Length..];
            }
            return _count - entries.Length;
        }

        // Keep the two structural moves out of the Set loop. Each helper can
        // inline its own edge traversal, row copy and swap without spilling the
        // other path's locals or invalidating the Set fast path's JIT budget.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ApplyAdd(World world, Entity entity, in T value)
        {
            if (!world.TryGetLocation(entity, out var record)) return false;
            world.ApplyTypedAdd(entity, record, Component<T>.ComponentType, in value);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ApplyRemove(World world, Entity entity)
        {
            if (!world.TryGetLocation(entity, out var record)) return false;
            world.RemoveComponent(entity, record, Component<T>.ComponentType);
            return true;
        }

        public override void EmitToDelta(FrameDelta delta)
        {
            var compType = Component<T>.ComponentType;
            for (var i = 0; i < _count; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.Kind == KindRemove)
                {
                    delta.AddRemove(entry.Entity, compType);
                    continue;
                }

                // One inlined writer for Add and Set keeps this loop within the
                // JIT's inlining budget.
                delta.AddComponentData(entry.Kind == KindAdd ? DeltaOpKind.Add : DeltaOpKind.Set,
                    entry.Entity, compType, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(ref entry.Value)));
            }
        }

        public override void PreflightEmbeddedPlaceholders(CommandStream stream)
        {
            var typeId = Component<T>.ComponentType;
            ReadOnlySpan<int> offsets = default;
            var offsetsResolved = false;

            for (var i = 0; i < _count; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.Kind == KindRemove)
                    continue;

                // Defer layout resolution until the first payload entry: Remove-only
                // and empty stores must never fail on an unresolvable layout (their
                // values are never resolved), regardless of what else is in the frame.
                if (!offsetsResolved)
                {
                    offsets = EntityFieldResolver.GetOffsets(typeId);
                    if (offsets.IsEmpty)
                        return;
                    offsetsResolved = true;
                }

                var data = MemoryMarshal.AsBytes(
                    MemoryMarshal.CreateReadOnlySpan(ref entry.Value, 1));
                stream.RejectEmbeddedPlaceholders(data, typeId, offsets, entry.Entity);
            }
        }

        public override void ReplacePlaceholders(ReadOnlySpan<Entity> resolveMap)
        {
            // Entry handles are never placeholders: CommandStream records only
            // real entities into stores. Only Entity fields inside payloads
            // can reference this frame's placeholders.
            var typeId = Component<T>.ComponentType;
            var offsetsResolved = false;

            for (var i = 0; i < _count; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.Kind == KindRemove)
                    continue;

                // Defer layout resolution until the first payload entry so Remove-only
                // and empty stores never fail here (their values are never resolved).
                if (!offsetsResolved)
                {
                    if (EntityFieldResolver.GetOffsets(typeId).IsEmpty)
                        return;
                    offsetsResolved = true;
                }

                EntityFieldResolver.ResolveInPlace(
                    MemoryMarshal.AsBytes(new Span<T>(ref entry.Value)),
                    typeId, resolveMap);
            }
        }

        // Repeated Clone of materialized entities must not rescan all writes
        // for every source. Index only after several scans of a large store.
        // Each chain preserves record order, including Remove then re-Add.
        private Dictionary<Entity, (int First, int Last)>? _overlay;
        private int[] _next = [];
        private int _indexed;
        private int _scans;

        private void ResetOverlay()
        {
            if (_indexed != 0) _overlay!.Clear();
            _indexed = _scans = 0;
        }

        public override void OverlayEntityEntries(Entity entity, CommandStream stream, int batchIdx)
        {
            if (_count <= 32 || _scans++ < 8)
            {
                for (var i = 0; i < _count; i++)
                    if (_entries[i].Entity == entity) Overlay(i, stream, batchIdx);
                return;
            }

            var index = _overlay ??= new(_count);
            ArrayGrowth.EnsureLength(ref _next, _count, 64);
            for (; _indexed < _count; _indexed++)
            {
                ref var chain = ref CollectionsMarshal.GetValueRefOrAddDefault(
                    index, _entries[_indexed].Entity, out var exists);
                if (exists) _next[chain.Last] = _indexed;
                else chain.First = _indexed;
                chain.Last = _indexed;
            }
            if (!index.TryGetValue(entity, out var match)) return;
            for (var i = match.First; ; i = _next[i])
            {
                Overlay(i, stream, batchIdx);
                if (i == match.Last) return;
            }
        }

        private void Overlay(int index, CommandStream stream, int batchIdx)
        {
            ref var entry = ref _entries[index];
            if (entry.Kind == KindRemove)
                stream.RemoveBatchComponent(batchIdx, Component<T>.ComponentType);
            else
                stream.WriteBatchComponent(batchIdx, entry.Value);
        }
    }
}
