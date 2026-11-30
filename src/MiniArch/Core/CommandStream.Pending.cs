using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniArch.Core;

public sealed partial class CommandStream
{
    // ── Pending entity materialization ─────────────────────────────────

    private void MaterializePending(in PendingBatchView view, Entity entity, int batchIdx)
    {
        var rawCount = view.CompCounts[batchIdx];
        if (rawCount == 0)
        {
            _world.MaterializeEmptyReservedEntity(entity);
            return;
        }

        MaterializeFromBatchBuffer(entity, view.Heads[batchIdx], view.Comps, view.Buf, rawCount);
    }

    private void MaterializeFromBatchBuffer(Entity entity, int headIdx,
        BatchedComponent[] comps, byte[] buf, int rawCount)
    {
        int[]? pooledIndices = null;
        Span<int> indices = rawCount <= 64
            ? stackalloc int[rawCount]
            : (pooledIndices = ArrayPool<int>.Shared.Rent(rawCount)).AsSpan(0, rawCount);

        ComponentType[]? pooledTypes = null;
        int[]? pooledOffsets = null;
        try
        {
            var idx = DeduplicateBatchChain(comps, headIdx, indices);
            if (idx == 0)
            {
                _world.MaterializeEmptyReservedEntity(entity);
                return;
            }

            // Build (type, offset) arrays and reconstruct component mask from deduped indices
            Span<ComponentType> typesFromBatch = idx <= 64
                ? stackalloc ComponentType[idx]
                : (pooledTypes = ArrayPool<ComponentType>.Shared.Rent(idx)).AsSpan(0, idx);
            Span<int> offsets = idx <= 64
                ? stackalloc int[idx]
                : (pooledOffsets = ArrayPool<int>.Shared.Rent(idx)).AsSpan(0, idx);

            var builder = new MaskBuilder();
            for (var i = 0; i < idx; i++)
            {
                ref var comp = ref comps[indices[i]];
                typesFromBatch[i] = comp.Type;
                offsets[i] = comp.Offset;
                builder.SetBit(comp.Type.Value);
            }

            var archetype = ResolveArchetype(builder.ToMask(), typesFromBatch[..idx]);

            unsafe
            {
                fixed (byte* ptr = buf)
                {
                    _world.MaterializeReservedEntityRaw(entity, archetype,
                        typesFromBatch[..idx], offsets[..idx], ptr);
                }
            }
        }
        finally
        {
            if (pooledIndices is not null) ArrayPool<int>.Shared.Return(pooledIndices);
            if (pooledTypes is not null) ArrayPool<ComponentType>.Shared.Return(pooledTypes);
            if (pooledOffsets is not null) ArrayPool<int>.Shared.Return(pooledOffsets);
        }
    }

    // Returns -1 when further probes for this raw count should be suppressed.
    private unsafe int MaterializeSimplePendingRun(
        in PendingBatchView view, int startBatch, int endBatch)
    {
        var componentCount = view.CompCounts[startBatch];
        var nextBatch = startBatch + 1;
        if (nextBatch >= endBatch ||
            view.Canceled[nextBatch] ||
            view.CompCounts[nextBatch] != componentCount)
            return 0;
        if (componentCount is <= 0 or > 512)
            return -1;

        Span<ComponentType> types = stackalloc ComponentType[componentCount];
        Span<int> columnIndices = stackalloc int[componentCount];
        Span<int> offsets = stackalloc int[componentCount];
        var builder = new MaskBuilder();
        var current = view.Heads[startBatch];
        for (var typeIdx = componentCount - 1; typeIdx >= 0; typeIdx--)
        {
            if (current < 0)
                return -1;

            ref var component = ref view.Comps[current];
            if (component.Removed || (uint)component.Type.Value >= 512u)
                return -1;

            types[typeIdx] = component.Type;
            builder.SetBit(component.Type.Value);
            current = component.Next;
        }

        var mask = builder.ToMask();
        if (current >= 0 || !World.IsMaskCanonical(mask, componentCount))
            return -1;

        var runCount = 1;
        for (var batchIdx = nextBatch; batchIdx < endBatch; batchIdx++)
        {
            if (view.Canceled[batchIdx] ||
                view.CompCounts[batchIdx] != componentCount ||
                !BatchChainMatchesTypes(in view, batchIdx, types))
                break;
            runCount++;
        }

        if (runCount == 1)
            return -1;

        var archetype = ResolveArchetype(mask, types);
        for (var i = 0; i < componentCount; i++)
            columnIndices[i] = archetype.GetComponentIndexFast(types[i]);

        fixed (byte* bufPtr = view.Buf)
        {
            var runEnd = startBatch + runCount;
            for (var batchIdx = startBatch; batchIdx < runEnd; batchIdx++)
            {
                current = view.Heads[batchIdx];
                for (var typeIdx = componentCount - 1; typeIdx >= 0; typeIdx--)
                {
                    ref var component = ref view.Comps[current];
                    offsets[typeIdx] = component.Offset;
                    current = component.Next;
                }

                _world.MaterializeReservedEntityRawAtColumns(
                    view.Entities[batchIdx], archetype, columnIndices, offsets, bufPtr);
            }
        }

        return runCount;
    }

    // ── Pending batch materialization ────────────────────────────────

    /// <summary>
    /// Shared pending-batch materialization loop used by both
    /// <see cref="Submit"/> (via <see cref="ApplyPrepared"/>) and
    /// <see cref="SubmitAndSnapshotAsync"/> (via <see cref="SubmitFrozenWhileWorkerOwnsState"/>).
    /// Walks batches in order. Homogeneous simple runs share their
    /// materialization plan; remaining batches use <see cref="MaterializePending"/>.
    /// </summary>
    private void MaterializePendingBatches(FrozenState frozen)
    {
        var view = frozen.Pending;
        var batchIdx = 0;
        var blockedRawCount = -1;
        while (batchIdx < view.Count)
        {
            if (view.Canceled[batchIdx])
            {
                blockedRawCount = -1;
                batchIdx++;
                continue;
            }

            var rawCount = view.CompCounts[batchIdx];
            if (rawCount != blockedRawCount)
            {
                blockedRawCount = -1;
                var probeResult = MaterializeSimplePendingRun(view, batchIdx, view.Count);
                if (probeResult > 0)
                {
                    batchIdx += probeResult;
                    continue;
                }
                if (probeResult < 0)
                    blockedRawCount = rawCount;
            }

            MaterializePending(view, view.Entities[batchIdx], batchIdx);
            batchIdx++;
        }
    }

    [DoesNotReturn]
    private static void ThrowBufferOverflow()
    {
        throw new InvalidOperationException(
            "CommandStream batch buffer overflow: total pending component data " +
            "exceeds int.MaxValue. Reduce the number or size of batched components " +
            "per frame.");
    }

    /// <summary>
    /// Verifies that a batch's linked-list chain exactly matches the expected
    /// component types in reverse write order with no <see cref="BatchedComponent.Removed"/>
    /// entries. The chain was built by successive <see cref="CommitBatchComponent"/>
    /// calls (LIFO head insertion), so walking from head yields
    /// <c>expectedTypes[N-1], expectedTypes[N-2], ..., expectedTypes[0]</c>.
    /// </summary>
    private static bool BatchChainMatchesTypes(in PendingBatchView view, int batchIdx,
        ReadOnlySpan<ComponentType> expectedTypes)
    {
        var componentCount = expectedTypes.Length;
        var current = view.Heads[batchIdx];
        for (var i = componentCount - 1; i >= 0; i--)
        {
            if (current < 0) return false;
            ref var bc = ref view.Comps[current];
            if (bc.Removed) return false;
            if (bc.Type != expectedTypes[i]) return false;
            current = bc.Next;
        }
        return current < 0;
    }

    // ── Pending entities → FrameDelta ops ─────────────────────────────

    /// <summary>
    /// Receives the pending-entity ops of a frame from
    /// <see cref="VisitPendingEntities{TSink}"/>. The budget preflight and the
    /// writer both implement it, so they can never disagree on which ops a
    /// frame contains. Implementations are structs: each instantiation is
    /// specialized and the per-op calls inline.
    /// </summary>
    private interface IPendingEntitySink
    {
        void Reserve(Entity entity, bool useMaxEntityWireSize);
        void Release(Entity entity);
        void Create(Entity entity, ReadOnlySpan<RawComponentValue> components, bool useMaxEntityWireSize);
    }

    private struct BudgetSink : IPendingEntitySink
    {
        public FrameDelta.Budget Budget;

        public void Reserve(Entity entity, bool useMaxEntityWireSize) =>
            Budget.AddReserve(entity, useMaxEntityWireSize);

        public void Release(Entity entity) => Budget.AddRelease(entity);

        public void Create(Entity entity, ReadOnlySpan<RawComponentValue> components, bool useMaxEntityWireSize) =>
            Budget.AddCreate(entity, components, useMaxEntityWireSize);
    }

    private readonly struct WriterSink : IPendingEntitySink
    {
        private readonly FrameDelta _delta;

        public WriterSink(FrameDelta delta) => _delta = delta;

        // The writer emits after deferred resolution, so every endpoint it
        // sees has its final width; useMaxEntityWireSize only matters to the budget.
        public void Reserve(Entity entity, bool useMaxEntityWireSize) => _delta.AddReserve(entity);
        public void Release(Entity entity) => _delta.AddRelease(entity);

        public void Create(Entity entity, ReadOnlySpan<RawComponentValue> components, bool useMaxEntityWireSize) =>
            _delta.AddCreate(entity, components);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldEmitPendingBatch(bool canceled, Entity entity, bool deferredMode)
        => deferredMode ? !canceled : !canceled || !entity.IsPlaceholder;

    /// <summary>
    /// Feeds the pending-entity ops of a frame (Reserve, then Create or
    /// Release) to <paramref name="sink"/> in wire order.
    /// </summary>
    private static void VisitPendingEntities<TSink>(
        ref TSink sink, in PendingBatchView view, bool deferredMode)
        where TSink : struct, IPendingEntitySink
    {
        var batchCanceled = view.Canceled;
        var batchEntities = view.Entities;
        var pendingBatchCount = view.Count;

        // Deferred (placeholder) mode: all Reserves first, then all Creates.
        // ReplayCore then has every placeholder seq->real mapping before it
        // reads any Create payload, which may reference other placeholders of
        // the same frame.
        if (deferredMode)
        {
            for (var i = 0; i < pendingBatchCount; i++)
            {
                if (ShouldEmitPendingBatch(batchCanceled[i], batchEntities[i], deferredMode))
                    sink.Reserve(batchEntities[i], useMaxEntityWireSize: false);
            }

            for (var i = 0; i < pendingBatchCount; i++)
            {
                if (ShouldEmitPendingBatch(batchCanceled[i], batchEntities[i], deferredMode))
                    VisitCreate(ref sink, view, i, useMaxEntityWireSize: false);
            }
            return;
        }

        // Real-id mode: one pass, Reserve + Create/Release per entity, so the
        // Release of a cancelled entity can recycle its id for a later Create
        // in the same frame.
        for (var i = 0; i < pendingBatchCount; i++)
        {
            var entity = batchEntities[i];
            var canceled = batchCanceled[i];

            // A cancelled deferred batch never reserved a source-world id, so it
            // has no allocator event to mirror. ResolveDeferredCreates leaves its
            // placeholder intact, which makes it recognisable here.
            if (!ShouldEmitPendingBatch(canceled, entity, deferredMode))
                continue;

            // The budget runs before deferred resolution so a budget failure
            // cannot consume allocator state. An unresolved placeholder may
            // resolve to any legal id/version width, so the budget charges the
            // maximum width for both of its endpoint occurrences.
            var useMaxEntityWireSize = entity.IsPlaceholder;
            sink.Reserve(entity, useMaxEntityWireSize);

            if (canceled)
                sink.Release(entity);
            else
                VisitCreate(ref sink, view, i, useMaxEntityWireSize);
        }
    }

    private static void VisitCreate<TSink>(
        ref TSink sink, in PendingBatchView view, int index, bool useMaxEntityWireSize)
        where TSink : struct, IPendingEntitySink
    {
        var entity = view.Entities[index];
        var rawCount = view.CompCounts[index];
        if (rawCount == 0)
        {
            sink.Create(entity, ReadOnlySpan<RawComponentValue>.Empty, useMaxEntityWireSize);
            return;
        }

        var rented = ArrayPool<RawComponentValue>.Shared.Rent(rawCount);
        var fillCount = 0;
        try
        {
            var componentCount = CollectCreateComponents(view, index, rented, out fillCount);
            sink.Create(entity, rented.AsSpan(0, componentCount), useMaxEntityWireSize);
        }
        finally
        {
            if (fillCount > 0)
                Array.Clear(rented, 0, fillCount);
            ArrayPool<RawComponentValue>.Shared.Return(rented);
        }
    }

    private static int CollectCreateComponents(
        in PendingBatchView view, int index, RawComponentValue[] destination, out int fillCount)
    {
        var outputCount = 0;
        fillCount = 0;
        var current = view.Heads[index];
        while (current >= 0)
        {
            ref var component = ref view.Comps[current];
            if (!component.Removed)
            {
                destination[outputCount++] = ReadRawFromBuf(view.Buf, component);
                fillCount = outputCount;
            }
            current = component.Next;
        }

        if (outputCount > 1)
            outputCount = SortAndDeduplicateComponents(destination.AsSpan(0, outputCount));
        return outputCount;
    }


    // ── Pending entity helpers ────────────────────────────────────────

    private void GrowPendingBatchFor(int entityId)
    {
        if (entityId < _frozen.PendingBatch.Length) return;

        // Max reasonable size: .NET array limit is ~2.14B elements; cap growth
        // below that to prevent overflow-induced infinite loop.
        const int maxPendingBatch = 0x40000000; // ~1B entries
        var newLen = _frozen.PendingBatch.Length == 0 ? 64 : _frozen.PendingBatch.Length;
        while (newLen <= entityId)
        {
            if (newLen > maxPendingBatch / 2) { newLen = maxPendingBatch; break; }
            newLen *= 2;
        }
        var next = new int[newLen];
        Array.Fill(next, -1);
        if (_frozen.PendingBatch.Length > 0)
            Array.Copy(_frozen.PendingBatch, next, _frozen.PendingBatch.Length);
        _frozen.PendingBatch = next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetPendingBatch(Entity entity, out int batchIdx)
    {
        if (entity == _lastCreated && _lastCreatedBatch >= 0)
        {
#if DEBUG
            if (entity.Id < 0)
            {
                var seq = entity.Version;
                if ((uint)seq >= (uint)_pendingBatchDeferredEpoch.Length ||
                    _pendingBatchDeferredEpoch[seq] != _world._deferredEpoch)
                {
                    batchIdx = -1;
                    return false;
                }
            }
#endif
            batchIdx = _lastCreatedBatch;
            return true;
        }

        if (entity.Id >= 0)
        {
            var id = entity.Id;
            if ((uint)(id - _pendingBatchMin) < (uint)(_pendingBatchMax - _pendingBatchMin) &&
                id < _frozen.PendingBatch.Length)
            {
                // Recycled FrozenState retains sparse id mappings beyond the active count.
                batchIdx = _frozen.PendingBatch[id];
                if ((uint)batchIdx < (uint)_frozen.PendingBatchCount &&
                    !_frozen.BatchCanceled[batchIdx] && _frozen.BatchEntities[batchIdx] == entity)
                    return true;
            }
        }
        else
        {
            var seq = entity.Version;
            if ((uint)seq < (uint)_deferredSeq)
            {
                batchIdx = _pendingBatchDeferredArr[seq];
                if (batchIdx >= 0 && (uint)batchIdx < (uint)_frozen.BatchCanceled.Length && !_frozen.BatchCanceled[batchIdx])
                {
#if DEBUG
                    if ((uint)seq >= (uint)_pendingBatchDeferredEpoch.Length ||
                        _pendingBatchDeferredEpoch[seq] != _world._deferredEpoch)
                        return false;
#endif
                    return true;
                }
            }
        }
        batchIdx = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CancelPendingEntity(Entity entity)
    {
        if (entity == _lastCreated)
            _lastCreatedBatch = -1;

        if (entity.Id >= 0)
        {
            var id = entity.Id;
            if (id < _frozen.PendingBatch.Length)
            {
                var batchIdx = _frozen.PendingBatch[id];
                if (batchIdx >= 0)
                {
                    _world.ReleaseReservedEntity(entity);
                    _frozen.PendingBatch[id] = -1;
                    _frozen.BatchHeads[batchIdx] = -1;
                    _frozen.BatchCompCounts[batchIdx] = 0;
                    _frozen.BatchCanceled[batchIdx] = true;
                    _frozen.CancelledBatchCount++;
                    _submitEpoch = _world.ReservedReleaseEpoch;
                }
            }
        }
        else
        {
            var seq = entity.Version;
            if ((uint)seq < (uint)_deferredSeq)
            {
                var batchIdx = _pendingBatchDeferredArr[seq];
                if (batchIdx >= 0)
                {
                    _pendingBatchDeferredArr[seq] = -1;
                    _frozen.BatchHeads[batchIdx] = -1;
                    _frozen.BatchCompCounts[batchIdx] = 0;
                    _frozen.BatchCanceled[batchIdx] = true;
                    _frozen.CancelledBatchCount++;
                }
            }
        }
    }

    // ── Batch buffer helpers ──────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WritePendingComponent<T>(int batchIdx, T component) where T : unmanaged
    {
        // T2.7 record-path probe: flag the frame if this value may contain a
        // placeholder ref (per-type static verdict; probe never throws). The
        // consume-time scan rejects flagged frames before any mutation.
        FlagFrameIfMayContainPlaceholder(component);

        var size = Unsafe.SizeOf<T>();
        var offset = ReserveBatchBufSpace(size);
        Unsafe.WriteUnaligned(ref _frozen.BatchBuf[offset], component);
        CommitBatchComponent(batchIdx, CommandTypeInfo<T>.Type, offset, size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReserveBatchBufSpace(int size)
    {
        if (_batchBufLen > int.MaxValue - size)
            ThrowBufferOverflow();
        if (_batchBufLen + size > _frozen.BatchBuf.Length)
            Array.Resize(ref _frozen.BatchBuf, Math.Max(_batchBufLen + size,
                Math.Min(_frozen.BatchBuf.Length == 0 ? 4096 : _frozen.BatchBuf.Length * 2, 0x7FFFFFC7)));
        var offset = _batchBufLen;
        _batchBufLen += size;
        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CommitBatchComponent(int batchIdx, ComponentType type, int offset, int size)
    {
        EnsureCapacity(ref _frozen.BatchComps, _batchCompTotal, 256);
        _frozen.BatchComps[_batchCompTotal] = new BatchedComponent
        {
            Type = type,
            Offset = offset,
            Size = size,
            Next = _frozen.BatchHeads[batchIdx],
        };
        _frozen.BatchHeads[batchIdx] = _batchCompTotal;
        _batchCompTotal++;
        _frozen.BatchCompCounts[batchIdx]++;
    }

    private void MarkBatchComponentRemoved(int batchIdx, ComponentType targetType)
    {
        var current = _frozen.BatchHeads[batchIdx];
        while (current >= 0)
        {
            ref var comp = ref _frozen.BatchComps[current];
            if (comp.Type == targetType)
                comp.Removed = true;
            current = comp.Next;
        }
    }

    // ── Archetype resolution ──────────────────────────────────────────

    /// <summary>
    /// Resolves an Archetype for a mask+types pair.
    /// Canonical masks (all IDs &lt; 512) use a small local cache (1-slot last +
    /// 8 slots, the slot chosen by mask hash once full) on top of the World-level
    /// resolver. Non-canonical masks bypass the local cache (they are not unique
    /// keys for the mask alone) and go directly to <see cref="World.GetOrCreateArchetype(ComponentMask, ReadOnlySpan{ComponentType})"/>.
    /// </summary>
    /// <remarks>
    /// The cache fields are intentionally unsynchronized: only materialization
    /// calls this, and it is single-threaded per <c>World</c>'s threading contract.
    /// </remarks>
    private Archetype ResolveArchetype(ComponentMask mask, scoped ReadOnlySpan<ComponentType> types)
    {
        // Non-canonical: bypass local cache (mask is not a unique key).
        if (!World.IsMaskCanonical(mask, types.Length))
            return _world.GetOrCreateArchetype(mask, types);

        // Zero-component mask: empty signature.
        if (mask.IsZero())
            return _world.GetOrCreateArchetype(Signature.Empty);

        // ── Canonical mask: use local cache ──
        if (_lastMaskArchetype is { } last && _lastMask.Equals(mask))
            return last;

        for (var i = 0; i < _maskCacheCount; i++)
        {
            ref var slot = ref _maskCache[i];
            if (slot.Mask.Equals(mask))
            {
                _lastMask = mask;
                _lastMaskArchetype = slot.Archetype;
                return slot.Archetype;
            }
        }

        // Cache miss: use World's unified resolver, then cache locally.
        var archetype = _world.GetOrCreateArchetype(mask, types);

        if (_maskCache.Length == 0)
            _maskCache = new MaskCacheSlot[MaskCacheSize];

        var slotIdx = _maskCacheCount < MaskCacheSize
            ? _maskCacheCount++
            : mask.GetHashCode() & (MaskCacheSize - 1);

        _maskCache[slotIdx] = new MaskCacheSlot(mask, archetype);
        _lastMask = mask;
        _lastMaskArchetype = archetype;
        return archetype;
    }

}
