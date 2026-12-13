using System.Runtime.CompilerServices;

namespace MiniArch.Core;

/// <summary>
/// Records deferred world mutations and owns their recording, submit, snapshot
/// and replay.
/// </summary>
/// <remarks>
/// Single-threaded: callers must not access the same stream concurrently.
/// </remarks>
public sealed partial class CommandStream
{
    private readonly World _world;

    // ── Frame state ───────────────────────────────────────────────────
    // A recorded frame has three parts, matching the FrameDelta phases:
    // pending creates (one batch per Create/Clone), component commands on
    // existing entities (one typed store per component type) and destroys of
    // existing entities. ResetFrame empties all of it.

    // Component commands on existing entities, indexed by component type id.
    private ComponentStore?[] _stores = [];

    // Destroys of existing entities, in record order.
    private Entity[] _destroyEntities = [];
    private int _destroyCount;

    // Pending creates: batch i is the frame's i-th Create/Clone. A batch's
    // components occupy a contiguous range in insertion order. Values live
    // in the byte arena; extending a range never moves the payloads.
    private int _pendingBatchCount;
    private int _cancelledBatchCount;
    private Batch[] _batches = [];
    private ComponentSlice[] _batchComps = [];
    // High-water mark, including relocated ranges and their spare capacity.
    private int _sliceEnd;
    private byte[] _batchBuf = [];
    private int _batchBufLen;
    // Reused by EmitCreate to sort one Create's components by type id.
    private ComponentSlice[] _createScratch = [];

    // Real-id lookup for pending creates: entity id -> batch index. Entries are
    // never reset; PendingIndex trusts one only while its batch still
    // holds that entity. Ids set this frame lie in [_pendingBatchMin, _pendingBatchMax).
    private int[] _pendingBatch = [];
    private int _pendingBatchMin = int.MaxValue;
    private int _pendingBatchMax;

    // Set by the record path when an explicit endpoint or component value may
    // need the consume-time entity-reference scan (PreflightEntityReferences);
    // monotonic within a frame. Conservative: superseded values may also set it.
    private bool _mayNeedEntityReferencePreflight;

    // Epoch guard: tracks _world.ReservedReleaseEpoch at the last known
    // consistent state. PreValidatePendingSlots fast-path compares this against
    // _world.ReservedReleaseEpoch to skip the O(N) scan when no release has occurred.
    // Sync it only where every live pending slot is known reserved (frame reset,
    // the scan itself, a cancel that was already in sync); syncing anywhere else
    // hides a foreign release of a pending slot.
    private int _submitEpoch;

    // Zero means there is no recorded frame. A frame is stamped only after its
    // first successful record.
    private ulong _frameTimeline;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StampRecordedFrame()
    {
        if (_frameTimeline == 0)
            _frameTimeline = _world.CommandTimeline;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfStaleFrame()
    {
        if (_frameTimeline != 0 && _frameTimeline != _world.CommandTimeline)
            throw new InvalidOperationException(
                "CommandStream contains commands recorded before World.RestoreState. Clear the old frame before recording or consuming commands.");
    }

    // Fast path for Add/Set immediately after Create on the same entity.
    private Entity _lastCreated;
    private int _lastCreatedBatch = -1;

    // Reused by component preflight. Each typed store gets a fresh epoch, so
    // presence state is isolated per component type without clearing the arrays.
    private int[] _preflightGenerations = [];
    private byte[] _preflightPresence = [];
    private int _preflightEpoch;

    // ── EntitySlot tracking ──────────────────────────────────────────
    // Registration array indexed by placeholder seq. Each entry is a linked
    // list of Slot objects that want to be notified when this seq is resolved.
    // Cleared after each resolution pass.
    private EntitySlot.Slot?[] _trackedBySeq = [];
    // Saved by Clear() for the Snapshot+Clear+Replay path. When Clear() is
    // called after Snapshot(), the tracked registrations are preserved here
    // so Replay() can resolve them after the underlying ReplayCore call.
    private EntitySlot.Slot?[]? _replayTrackedBySeq;
    // Set by Snapshot(), consumed by Clear(). When true, Clear() preserves
    // _trackedBySeq into _replayTrackedBySeq for subsequent Replay().
    // When false (e.g. user abandons a frame), registrations are dropped.
    private bool _pendingReplay;

    // ── Construction ───────────────────────────────────────────────────

    /// <summary>
    /// Initializes a new instance bound to the specified world for deferred command recording.
    /// </summary>
    /// <param name="world">The world the stream records against and applies to.</param>
    /// <param name="deferredEntities">
    /// The stream's entity-id mode, fixed for its lifetime.
    /// When <c>true</c>, <c>Create</c> and <c>Clone</c> produce
    /// placeholder entities (negative ids) instead of allocating real ids from
    /// the host <see cref="World"/>, and <see cref="Snapshot"/> emits a
    /// placeholder-id <see cref="FrameDelta"/> suitable for multi-host lockstep
    /// where each peer owns an independent <see cref="World"/> and id allocator.
    /// Component fields of type <see cref="Entity"/> that reference these
    /// placeholders are resolved automatically by <see cref="Submit"/> and
    /// <see cref="Replay(FrameDelta, Boolean)"/>.
    /// When <c>false</c> (default), <c>Create</c> and <c>Clone</c>
    /// allocate real ids immediately and <see cref="Snapshot"/> emits a real-id delta.
    /// </param>
    /// <example>
    /// <code>
    /// var stream = new CommandStream(world, deferredEntities: true);
    /// var target = stream.Create();
    /// var follower = stream.Create();
    /// stream.Add(follower, new AIFollow { Target = target });
    /// // Target is a placeholder, resolved automatically on Submit/Replay.
    /// </code>
    /// </example>
    public CommandStream(World world, bool deferredEntities = false)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _deferredEntities = deferredEntities;
    }

    // Fixed at construction: a frame is either all placeholder creates or all
    // real-id creates, so no consumer has to handle a mixed frame.
    private readonly bool _deferredEntities;

    // ── Create / Clone helpers ─────────────────────────────────────────

    /// <summary>
    /// Shared create logic used by <see cref="Create"/> and <see cref="Clone"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity CreateCore()
    {
        ThrowIfStaleFrame();
        var index = _pendingBatchCount;
        ArrayGrowth.EnsureLength(ref _batches, index + 1, 16);
        var entity = _deferredEntities ? new Entity(-1, index) : ReserveReal(index);
        _batches[index] = new Batch { Entity = entity, Start = _sliceEnd };
        _pendingBatchCount = index + 1;
        _lastCreated = entity;
        _lastCreatedBatch = index;
        StampRecordedFrame();
        return entity;
    }

    private Entity ReserveReal(int index)
    {
        var entity = _world.ReserveEntity();
        ArrayGrowth.EnsureLength(ref _pendingBatch, entity.Id + 1, 64);
        _pendingBatch[entity.Id] = index;
        if (entity.Id < _pendingBatchMin) _pendingBatchMin = entity.Id;
        if (entity.Id >= _pendingBatchMax) _pendingBatchMax = entity.Id + 1;
        return entity;
    }

    // Index destroys only on demand. Clone interleaved with Destroy would
    // otherwise scan a growing prefix for every clone (quadratic).
    private HashSet<Entity>? _cloneExclusions;
    private int _indexedDestroys;

    private bool IsSourceQueuedForDestroy(Entity source)
    {
        if (_destroyCount <= 16)
            return _destroyEntities.AsSpan(0, _destroyCount).Contains(source);

        var set = _cloneExclusions ??= new();
        for (; _indexedDestroys < _destroyCount; _indexedDestroys++)
            set.Add(_destroyEntities[_indexedDestroys]);
        return set.Contains(source);
    }

    /// <summary>
    /// Copies a materialized source entity's components into the clone's batch,
    /// then overlays this frame's Add/Set/Remove of the source on top, with the
    /// same last-write-wins operations recording uses.
    /// </summary>
    private void CloneMaterializedComponents(Entity source, EntityRecord info, int batchIdx)
    {
        var archetype = info.Archetype!;
        var sourceRow = info.RowIndex;
        var components = archetype.Signature.AsSpan();
        for (var i = 0; i < components.Length; i++)
        {
            var size = archetype._elementSizes[i];
            var offset = ReserveBatchBufSpace(size);
            unsafe
            {
                fixed (byte* ptr = &_batchBuf[offset])
                    archetype.ReadComponentRaw(i, sourceRow, ptr);
            }
            CommitBatchComponent(batchIdx, components[i], offset, size);
        }

        foreach (var store in _stores)
            store?.OverlayEntityEntries(source, this, batchIdx);

        // Probe only the final values: archetype bytes that an overlay
        // superseded or removed must not flag the frame.
        foreach (var component in Components(batchIdx))
        {
            FlagFrameIfMayContainPlaceholder(component.Type,
                new ReadOnlySpan<byte>(_batchBuf, component.Offset, component.Size));
        }
    }

    private void CopyComponentsFromBatch(int srcBatchIdx, int cloneBatchIdx)
    {
        // Preserve the original newest-first clone order. A span over the
        // old array remains valid if writing the clone grows the arena.
        var components = Components(srcBatchIdx);
        for (var i = components.Length - 1; i >= 0; i--)
        {
            var source = components[i];
            var offset = ReserveBatchBufSpace(source.Size);
            Buffer.BlockCopy(_batchBuf, source.Offset, _batchBuf, offset, source.Size);
            CommitBatchComponent(cloneBatchIdx, source.Type, offset, source.Size);
        }
    }

    // ── Destroy helpers ───────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendDestroy(Entity entity)
    {
        FlagFrameIfEntityEndpointNeedsPreflight(entity);
        ArrayGrowth.EnsureLength(ref _destroyEntities, _destroyCount + 1, 64);
        _destroyEntities[_destroyCount++] = entity;
        StampRecordedFrame();
    }

    // ── Store management ──────────────────────────────────────────────

    // Tier 1 can fold a static readonly int but not a ComponentType struct.
    private static class StoreId<T> where T : unmanaged
    {
        internal static readonly int Value = Component<T>.ComponentType.Value;
    }

    // Component ids already are dense keys. Keep allocation out of callers
    // recording several different types in a single loop.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ComponentStore<T> GetOrCreateStore<T>() where T : unmanaged
    {
        var id = StoreId<T>.Value;
        var stores = _stores;
        if ((uint)id < (uint)stores.Length && stores[id] is { } store)
            return Unsafe.As<ComponentStore<T>>(store);
        return CreateStore<T>(id);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ComponentStore<T> CreateStore<T>(int id) where T : unmanaged
    {
        ArrayGrowth.EnsureLength(ref _stores, id + 1, 1);
        var store = new ComponentStore<T>();
        _stores[id] = store;
        return store;
    }

    // Scratch seq -> real map for ResolveDeferredCreates, indexed by
    // placeholder.Version (== batch index). Only the frame prefix is written;
    // cancelled entries receive Entity(-1, -1) instead of a real id.
    private Entity[] _resolveMap = [];

    // ── Clear ─────────────────────────────────────────────────────────

    /// <summary>
    /// Resets the stream to its initial state, discarding all recorded commands
    /// without applying them to the World. Real entity ids that the frame still
    /// holds as reservations (from Create/Clone on a stream constructed with
    /// <c>deferredEntities: false</c>) are released back to the World's free list;
    /// placeholder creates reserve nothing. A frame recorded before
    /// <see cref="World.RestoreState"/> is discarded without releasing anything,
    /// and Clear() is the way to drop such a frame before reusing the stream.
    ///
    /// Use this for relay-only scenarios where recorded commands are forwarded as
    /// a FrameDelta (via <see cref="Snapshot"/>) but should not run locally.
    /// For the normal "record and apply" flow, prefer <see cref="Submit"/>,
    /// which materializes entities into the World and then clears.
    /// </summary>
    public void Clear()
    {
        Clear(releaseReserved: true);
    }

    private void Clear(bool releaseReserved)
    {
        // Restore can give the same (id, version) reservation to another stream;
        // an old frame must drop its batches without releasing that reservation.
        var stale = _frameTimeline != 0 && _frameTimeline != _world.CommandTimeline;

        // A successful Submit materialized every non-cancelled batch entity and
        // passes releaseReserved: false. Clear() and a failed Submit pass true:
        // batch entities may still be reserved, so their ids go back to the
        // World's free list here. The pending-batch index is not reset (see
        // _pendingBatch).
        if (releaseReserved && !stale)
        {
            for (var i = 0; i < _pendingBatchCount; i++)
            {
                // A cancelled immediate batch was already released by
                // CancelPendingEntity, which advanced the slot version, so this
                // handle no longer matches and TryReleaseReserved is a no-op for it.
                var entity = _batches[i].Entity;
                if (entity.Id >= 0)
                    _world.TryReleaseReserved(entity);
            }
        }
        // Snapshot before Clear keeps the tracked registrations for a following
        // Replay(resolveSlots: true). Otherwise they are dropped, so a later
        // Replay cannot resolve the slots of an abandoned or stale frame.
        _replayTrackedBySeq = _pendingReplay && !stale ? _trackedBySeq : null;
        _trackedBySeq = [];
        ResetFrame();
        _submitEpoch = _world.ReservedReleaseEpoch;
    }

    /// <summary>
    /// Empties the frame: store commands, the pending-batch and destroy
    /// counters, the record-path caches and the frame stamp. Underlying arrays
    /// keep stale data, but every reader indexes by count and every allocator
    /// re-initialises a slot before exposing it.
    /// </summary>
    private void ResetFrame()
    {
        foreach (var store in _stores)
            store?.Clear();

        if (_indexedDestroys != 0)
        {
            _cloneExclusions!.Clear();
            _indexedDestroys = 0;
        }
        _destroyCount = 0;
        _pendingBatchCount = 0;
        _cancelledBatchCount = 0;
        _mayNeedEntityReferencePreflight = false;
        _pendingBatchMin = int.MaxValue;
        _pendingBatchMax = 0;
        _sliceEnd = 0;
        _batchBufLen = 0;
        _lastCreated = default;
        _lastCreatedBatch = -1;
        _frameTimeline = 0;
        _pendingReplay = false;
    }

    // ── EntitySlot registration and resolution ──────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RegisterTrackedSlot(EntitySlot.Slot slot, int seq)
    {
        ArrayGrowth.EnsureLength(ref _trackedBySeq, seq + 1, 16);
        slot.Next = _trackedBySeq[seq];
        _trackedBySeq[seq] = slot;
    }

    /// <summary>
    /// Resolves all tracked slots using the World's replay placeholder map.
    /// Called after <see cref="Replay(FrameDelta, Boolean)"/> when the
    /// <c>resolveSlots</c> parameter is <c>true</c>.
    /// </summary>
    private void ResolveTrackedSlotsFromReplay()
    {
        var slots = _replayTrackedBySeq;
        _replayTrackedBySeq = null;
        if (slots is not null)
            ResolveSlots(slots, _world.ReplayPlaceholderMap);
    }

    /// <summary>
    /// Points each tracked slot at its seq's real entity in <paramref name="map"/>
    /// (an entry with <c>Id &lt; 0</c> is cancelled or unmapped and leaves the slot
    /// unresolved), then drops the per-seq chains.
    /// </summary>
    private static void ResolveSlots(EntitySlot.Slot?[] slots, ReadOnlySpan<Entity> map)
    {
        for (var seq = 0; seq < slots.Length; seq++)
        {
            var s = slots[seq];
            if (s is null) continue;

            var hasReal = (uint)seq < (uint)map.Length && map[seq].Id >= 0;
            while (s is not null)
            {
                var next = s.Next;
                if (hasReal)
                    s.Entity = map[seq];
                s.Next = null;  // break chain so Slot doesn't retain linked list
                s = next;
            }

            slots[seq] = null;
        }
    }

    /// <summary>
    /// Gives every live placeholder create of the frame a real id and rewrites
    /// the frame's placeholder references (store values, pending component
    /// values, tracked slots) to it. Submit only: the frame is reset afterwards.
    /// </summary>
    private void ResolveDeferredCreates()
    {
        if (!_deferredEntities || _pendingBatchCount == 0)
            return;

        // Only this frame's prefix of the scratch map is reset and read, so a
        // past spawn wave does not cost every later frame.
        ArrayGrowth.EnsureLength(ref _resolveMap, _pendingBatchCount, 64);
        var resolveMap = _resolveMap.AsSpan(0, _pendingBatchCount);
        for (var seq = 0; seq < resolveMap.Length; seq++)
        {
            ref var batch = ref _batches[seq];
            if (!batch.Canceled) batch.Entity = _world.ReserveEntity();
            resolveMap[seq] = batch.Canceled ? new Entity(-1, -1) : batch.Entity;
        }

        if (_mayNeedEntityReferencePreflight) ResolveReferences(resolveMap);
        ResolveSlots(_trackedBySeq, resolveMap);
    }

    private void ResolveReferences(ReadOnlySpan<Entity> resolveMap)
    {
        foreach (var store in _stores)
            store?.ReplacePlaceholders(resolveMap);

        // Resolve embedded Entity refs in each live pending entity's final values.
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            if (_batches[i].Canceled)
                continue;

            foreach (var component in Components(i))
            {
                EntityFieldResolver.ResolveInPlace(
                    new Span<byte>(_batchBuf, component.Offset, component.Size),
                    component.Type, resolveMap);
            }
        }
    }

    private struct Batch
    {
        public Entity Entity;
        // Negative filter only. Ids 64 apart collide; Remove never clears a bit.
        public ulong TypeBits;
        public int Start;
        public int Count;
        // Only spare slots need a limit. The owned range ends at
        // max(Start + Count, Limit); plain tail appends never update Limit.
        public int Limit;
        public bool Canceled;
    }
}
