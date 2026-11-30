using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
    private ComponentStore?[] _stores;

    // Destroys of existing entities, in record order.
    private Entity[] _destroyEntities = [];
    private int _destroyCount;

    // Pending creates: batch i is the frame's i-th Create/Clone. A batch's
    // components form a chain through _batchComps (newest first) whose values
    // live in _batchBuf.
    private int _pendingBatchCount;
    private int _cancelledBatchCount;
    private Entity[] _batchEntities = [];
    private bool[] _batchCanceled = [];
    private int[] _batchHeads = [];
    private int[] _batchCompCounts = [];
    private BatchedComponent[] _batchComps = [];
    private int _batchCompTotal;
    private byte[] _batchBuf = [];
    private int _batchBufLen;
    // Reused by EmitCreate to sort one Create's components by type id.
    private RawComponentValue[] _createScratch = [];

    // Real-id lookup for pending creates: entity id -> batch index, -1 when the
    // id is not pending. Only ids in [_pendingBatchMin, _pendingBatchMax) are set.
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

    // Local archetype cache keyed by ComponentMask. Archetypes live as long as
    // the World and _world never changes, so entries never go stale.
    private const int MaskCacheSize = 8;
    private MaskCacheSlot[] _maskCache = [];
    private int _maskCacheCount;
    private ComponentMask _lastMask;
    private Archetype? _lastMaskArchetype;

    private readonly record struct MaskCacheSlot(ComponentMask Mask, Archetype Archetype);

    // Fast path for Add/Set immediately after Create on the same entity.
    private Entity _lastCreated;
    private int _lastCreatedBatch = -1;

    // 2-slot LRU cache for GetOrCreateStore<T>() — avoids Stores array lookup
    // on repeated/alternating Set<T>/Add<T>/Remove<T> calls.
    private int _lastStoreId0 = -1;
    private ComponentStore? _lastStore0;
    private int _lastStoreId1 = -1;
    private ComponentStore? _lastStore1;

    // Dirty flag to avoid scanning _stores when there are no
    // component store commands (common no-op Submit case).
    private bool _hasStoreCommands;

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
    private int _trackedMaxSeq;
    // Saved by Clear() for the Snapshot+Clear+Replay path. When Clear() is
    // called after Snapshot(), the tracked registrations are preserved here
    // so Replay() can resolve them after the underlying ReplayCore call.
    private EntitySlot.Slot?[]? _replayTrackedBySeq;
    private int _replayTrackedMaxSeq;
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
        _stores = new ComponentStore?[ComponentRegistry.Shared.ComponentTypeCount];
    }

    // Fixed at construction: a frame is either all placeholder creates or all
    // real-id creates, so no consumer has to handle a mixed frame.
    private readonly bool _deferredEntities;

    // ── Record API ────────────────────────────────────────────────────

    /// <summary>
    /// Shared create logic used by <see cref="Create"/> and <see cref="Clone"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity CreateCore() => _deferredEntities ? CreateDeferredImpl() : CreateImpl();

    // ── EntitySlot API ───────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RegisterTrackedSlot(EntitySlot.Slot slot, int seq)
    {
        ArrayGrowth.EnsureLength(ref _trackedBySeq, seq + 1, 16);
        slot.Next = _trackedBySeq[seq];
        _trackedBySeq[seq] = slot;
        if (seq >= _trackedMaxSeq) _trackedMaxSeq = seq + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity CreateImpl()
    {
        ThrowIfStaleFrame();
        var entity = _world.ReserveEntity();
        GrowPendingBatchFor(entity.Id);
        var batchIdx = AllocBatchSlot(entity);
        _pendingBatch[entity.Id] = batchIdx;
        if (entity.Id < _pendingBatchMin) _pendingBatchMin = entity.Id;
        if (entity.Id >= _pendingBatchMax) _pendingBatchMax = entity.Id + 1;
        _lastCreated = entity;
        _lastCreatedBatch = batchIdx;
        _submitEpoch = _world.ReservedReleaseEpoch;
        StampRecordedFrame();
        return entity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity CreateDeferredImpl()
    {
        ThrowIfStaleFrame();
        var seq = _deferredSeq++;
        var placeholder = new Entity(-1, seq);
        ArrayGrowth.EnsureLength(ref _pendingBatchDeferredArr, seq + 1, 64);
#if DEBUG
        ArrayGrowth.EnsureLength(ref _pendingBatchDeferredEpoch, seq + 1, 64);
        _pendingBatchDeferredEpoch[seq] = _world._deferredEpoch;
#endif
        var batchIdx = AllocBatchSlot(placeholder);
        _pendingBatchDeferredArr[seq] = batchIdx;
        _lastCreated = placeholder;
        _lastCreatedBatch = batchIdx;
        StampRecordedFrame();
        return placeholder;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int AllocBatchSlot(Entity entity)
    {
        ArrayGrowth.EnsureLength(ref _batchHeads, _pendingBatchCount + 1, 16);
        ArrayGrowth.EnsureLength(ref _batchCompCounts, _pendingBatchCount + 1, 16);
        if (_pendingBatchCount >= _batchEntities.Length)
            Array.Resize(ref _batchEntities, _batchHeads.Length);
        if (_pendingBatchCount >= _batchCanceled.Length)
            Array.Resize(ref _batchCanceled, _batchHeads.Length);
        var batchIdx = _pendingBatchCount++;
        _batchHeads[batchIdx] = -1;
        _batchCompCounts[batchIdx] = 0;
        _batchEntities[batchIdx] = entity;
        _batchCanceled[batchIdx] = false;
        return batchIdx;
    }

    private bool IsSourceQueuedForDestroy(Entity source)
    {
        for (var i = 0; i < _destroyCount; i++)
            if (_destroyEntities[i] == source) return true;
        return false;
    }

    /// <summary>
    /// Copies components from a materialized (world-archetype) source entity into the clone's
    /// batch buffer. Reads archetype storage + pending component store overlays via
    /// <see cref="ComponentMerger"/>.
    /// </summary>
    private void CloneMaterializedComponents(Entity source, EntityRecord info, int batchIdx)
    {
        var archetype = info.Archetype!;
        var sourceRow = info.RowIndex;
        var components = archetype.Signature.AsSpan();

        // Step 1: keep the common path on the stack, but support larger archetypes.
        ComponentType[]? pooledTypes = null;
        int[]? pooledOffsets = null;
        int[]? pooledSizes = null;
        Span<ComponentType> mergedTypes = components.Length <= 64
            ? stackalloc ComponentType[64]
            : (pooledTypes = ArrayPool<ComponentType>.Shared.Rent(components.Length))
                .AsSpan(0, components.Length);
        Span<int> mergedOffsets = components.Length <= 64
            ? stackalloc int[64]
            : (pooledOffsets = ArrayPool<int>.Shared.Rent(components.Length))
                .AsSpan(0, components.Length);
        Span<int> mergedSizes = components.Length <= 64
            ? stackalloc int[64]
            : (pooledSizes = ArrayPool<int>.Shared.Rent(components.Length))
                .AsSpan(0, components.Length);
        var count = 0;

        // Step 2: one ComponentMerger scans all stores
        var merger = new ComponentMerger(this, mergedTypes, mergedOffsets, mergedSizes, ref count);

        try
        {
            for (var i = 0; i < components.Length; i++)
            {
                var ct = components[i];
                var size = archetype._elementSizes[i];
                var offset = ReserveBatchBufSpace(size);
                unsafe
                {
                    fixed (byte* ptr = &_batchBuf[offset])
                        archetype.ReadComponentRaw(i, sourceRow, ptr);
                }
                mergedTypes[count] = ct;
                mergedOffsets[count] = offset;
                mergedSizes[count] = size;
                count++;
            }

            var stores = _stores;
            for (var s = 0; s < stores.Length; s++)
            {
                var store = stores[s];
                if (store is null) continue;
                store.ForEachEntityEntry(source, ref merger);
            }

            // Step 3: Read final arrays from merger (may have grown past initial capacity)
            var finalTypes = merger.Types;
            var finalOffsets = merger.Offsets;
            var finalSizes = merger.Sizes;
            var finalCount = merger.Count;

            for (var i = 0; i < finalCount; i++)
            {
                // Probe the merger's FINAL effective values (archetype raw copy +
                // store overlay merged) — raw archetype bytes that an overlay
                // supersedes or removes must not flag the frame.
                FlagFrameIfMayContainPlaceholder(finalTypes[i],
                    new ReadOnlySpan<byte>(_batchBuf, finalOffsets[i], finalSizes[i]));
                CommitBatchComponent(batchIdx, finalTypes[i], finalOffsets[i], finalSizes[i]);
            }
        }
        finally
        {
            merger.ReturnRented();
            if (pooledTypes is not null)
                ArrayPool<ComponentType>.Shared.Return(pooledTypes);
            if (pooledOffsets is not null)
                ArrayPool<int>.Shared.Return(pooledOffsets);
            if (pooledSizes is not null)
                ArrayPool<int>.Shared.Return(pooledSizes);
        }
    }

    private void CopyComponentsFromBatch(int srcBatchIdx, int cloneBatchIdx)
    {
        // Copy each value of the source chain into the clone's own buffer space.
        // ReserveBatchBufSpace may replace _batchBuf and CommitBatchComponent may
        // replace _batchComps, so the source node is read by value first.
        var current = _batchHeads[srcBatchIdx];
        while (current >= 0)
        {
            var source = _batchComps[current];
            var offset = ReserveBatchBufSpace(source.Size);
            Buffer.BlockCopy(_batchBuf, source.Offset, _batchBuf, offset, source.Size);
            CommitBatchComponent(cloneBatchIdx, source.Type, offset, source.Size);
            current = source.Next;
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

    private ComponentStore<T> GetOrCreateStore<T>() where T : unmanaged
    {
        var id = CommandTypeInfo<T>.Type.Value;
        Debug.Assert(id >= 0, "Component type id must be non-negative.");

        // Dirty: caller will write to this store. Must be set before any cache-hit return
        // because the cache survives Clear() —a post-Clear cache hit still dirties the stream.
        // Conditional write avoids repeated store-buffer / cache-line pressure in the hot path.
        if (!_hasStoreCommands) _hasStoreCommands = true;

        // 2-slot LRU cache: avoids Stores array lookups for repeated/alternating types.
        if (_lastStoreId0 == id)
            return Unsafe.As<ComponentStore<T>>(_lastStore0!);
        if (_lastStoreId1 == id)
        {
            // Promote slot1 to most-recently-used.
            (_lastStoreId0, _lastStoreId1) = (_lastStoreId1, _lastStoreId0);
            (_lastStore0, _lastStore1) = (_lastStore1, _lastStore0);
            return Unsafe.As<ComponentStore<T>>(_lastStore0!);
        }

        ArrayGrowth.EnsureLength(ref _stores, id + 1, 16);
        var stores = _stores;

        ref var slot = ref MemoryMarshal.GetArrayDataReference(stores);
        slot = ref Unsafe.Add(ref slot, id);
        var store = slot;
        if (store is null)
        {
            store = new ComponentStore<T>();
            slot = store;
        }

        Debug.Assert(store is ComponentStore<T>,
            $"Slot {id} holds {store.GetType()} but expected ComponentStore<{typeof(T)}>.");

        // Insert into LRU cache (evict least-recently-used).
        _lastStoreId1 = _lastStoreId0; _lastStore1 = _lastStore0;
        _lastStoreId0 = id; _lastStore0 = store;

        return Unsafe.As<ComponentStore<T>>(store);
    }

    private int _deferredSeq;
    private int[] _pendingBatchDeferredArr = [];
    // Pooled seq -> real map for ResolveDeferredCreates, indexed by
    // placeholder.Version (== seq). Filled with the Entity(-1, -1) sentinel on
    // each use; Id < 0 means cancelled/unresolved, real ids are >= 0.
    private Entity[]? _resolveMapPool;
#if DEBUG
    private int[] _pendingBatchDeferredEpoch = [];
#endif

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

        // Submit path: every non-cancelled batch entity has been materialized to
        // alive by ApplyPrepared, so TryReleaseReserved returns false and
        // we just drop the pending-batch index.
        // Snapshot/relay path (or Submit exception path): batch entities may still
        // be in the reserved state, so we release their ids back to the World's
        // free list here. Either way Clear is self-sufficient —it does not rely
        // on the caller having materialized anything.
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            var entity = _batchEntities[i];
            if (entity.Id < 0) continue;
            _pendingBatch[entity.Id] = -1;
            // A cancelled immediate batch was already released by
            // CancelPendingEntity, which advanced the slot version, so this
            // handle no longer matches and TryReleaseReserved is a no-op for it.
            if (releaseReserved && !stale)
                _world.TryReleaseReserved(entity);
        }
        if (_pendingReplay && !stale)
        {
            // Snapshot was called before Clear —preserve tracked registrations
            // so Replay() can resolve them after the underlying ReplayCore call.
            _replayTrackedBySeq = _trackedBySeq;
            _replayTrackedMaxSeq = _trackedMaxSeq;
        }
        else
        {
            // No pending replay: discard any stale saved registrations and
            // the active tracked slots. This prevents abandoned-frame slots
            // from being resolved by a future Replay() call.
            _replayTrackedBySeq = null;
            _replayTrackedMaxSeq = 0;
        }
        _trackedBySeq = [];
        _trackedMaxSeq = 0;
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

        _destroyCount = 0;
        _pendingBatchCount = 0;
        _cancelledBatchCount = 0;
        _mayNeedEntityReferencePreflight = false;
        _pendingBatchMin = int.MaxValue;
        _pendingBatchMax = 0;
        _batchCompTotal = 0;
        _batchBufLen = 0;
        _lastCreated = default;
        _lastCreatedBatch = -1;
        _hasStoreCommands = false;
        _frameTimeline = 0;
        _deferredSeq = 0;
        _pendingReplay = false;
#if DEBUG
        _pendingBatchDeferredEpoch = [];
        _world._deferredEpoch++;
#endif
    }

    // ── Deferred entity resolution ────────────────────────────────────

    // ── EntitySlot resolution ────────────────────────────────────────

    /// <summary>
    /// Resolves all tracked slots using a Submit-path resolve map.
    /// Called at the end of <see cref="ResolveDeferredCreates"/>.
    /// </summary>
    private void ResolveTrackedSlots(Entity[] resolveMap, int mapLen)
    {
        if (_trackedMaxSeq == 0) return;

        var max = Math.Min(_trackedMaxSeq, _trackedBySeq.Length);
        for (var seq = 0; seq < max; seq++)
        {
            var s = _trackedBySeq[seq];
            if (s is null) continue;

            var hasReal = (uint)seq < (uint)mapLen && resolveMap[seq].Id >= 0;

            while (s is not null)
            {
                var next = s.Next;
                if (hasReal)
                    s.Entity = resolveMap[seq];
                s.Next = null;  // break chain so Slot doesn't retain linked list
                s = next;
            }

            _trackedBySeq[seq] = null;
        }

        _trackedMaxSeq = 0;
    }

    /// <summary>
    /// Resolves all tracked slots using the World's replay placeholder map.
    /// Called after <see cref="Replay(FrameDelta, Boolean)"/> when the
    /// <c>resolveSlots</c> parameter is <c>true</c>.
    /// </summary>
    private void ResolveTrackedSlotsFromReplay()
    {
        var slots = _replayTrackedBySeq;
        var maxSeq = _replayTrackedMaxSeq;
        _replayTrackedBySeq = null;
        _replayTrackedMaxSeq = 0;

        if (maxSeq == 0) return;

        var max = Math.Min(maxSeq, slots!.Length);
        for (var seq = 0; seq < max; seq++)
        {
            var s = slots[seq];
            if (s is null) continue;

            if (_world.TryResolvePlaceholder(new Entity(-1, seq), out var real))
            {
                while (s is not null)
                {
                    var next = s.Next;
                    s.Entity = real;
                    s.Next = null;
                    s = next;
                }
            }

            slots[seq] = null;
        }
    }

    private void ResolveDeferredCreates()
    {
        // Discard any pending-replay registrations —they belong to a
        // previous Snapshot+Clear cycle that was not followed by Replay.
        _replayTrackedBySeq = null;
        _replayTrackedMaxSeq = 0;

        if (_deferredSeq == 0)
            return;

        // The pooled map keeps its peak length; only this frame's prefix is
        // reset and read, so a past spawn wave does not cost every later frame.
        var mapLength = _deferredSeq;
        var resolveMap = _resolveMapPool ?? [];
        _resolveMapPool = null;
        ArrayGrowth.EnsureLength(ref resolveMap, mapLength, 64);
        resolveMap.AsSpan(0, mapLength).Fill(new Entity(-1, -1)); // IsUnmappedSentinel

        for (var seq = 0; seq < _deferredSeq; seq++)
        {
            var batchIdx = _pendingBatchDeferredArr[seq];
            _pendingBatchDeferredArr[seq] = -1;
            if (batchIdx < 0)
                continue;
            if ((uint)batchIdx < (uint)_batchCanceled.Length && _batchCanceled[batchIdx])
                continue;

            var real = _world.ReserveEntity();
            resolveMap[seq] = real;

            _batchEntities[batchIdx] = real;

            GrowPendingBatchFor(real.Id);
            _pendingBatch[real.Id] = batchIdx;
            if (real.Id < _pendingBatchMin) _pendingBatchMin = real.Id;
            if (real.Id >= _pendingBatchMax) _pendingBatchMax = real.Id + 1;
        }

        _deferredSeq = 0;
#if DEBUG
        _pendingBatchDeferredEpoch = [];
#endif

        var resolveSpan = new ReadOnlySpan<Entity>(resolveMap, 0, mapLength);
        foreach (var store in _stores)
            store?.ReplacePlaceholders(resolveSpan);

        // Resolve embedded Entity refs in each live pending entity's final values.
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            if (_batchCanceled[i])
                continue;

            var current = _batchHeads[i];
            while (current >= 0)
            {
                ref var component = ref _batchComps[current];
                EntityFieldResolver.ResolveInPlace(
                    new Span<byte>(_batchBuf, component.Offset, component.Size),
                    component.Type, resolveSpan);
                current = component.Next;
            }
        }

        _resolveMapPool = resolveMap;

        // Resolve tracked EntitySlots using this frame's prefix of the map.
        ResolveTrackedSlots(resolveMap, mapLength);
    }

    private struct BatchedComponent
    {
        public ComponentType Type;
        public int Offset;
        public int Size;
        public int Next;
    }
}
