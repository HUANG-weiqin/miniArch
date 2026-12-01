using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MiniArch.Core;

public sealed partial class CommandStream
{
    // ── Pending batch chains ─────────────────────────────────────────
    //
    // A pending entity's components form a chain through _batchComps (newest
    // first) with exactly one node per component type: Add/Set of a type the
    // chain already holds overwrites its bytes in place, and Remove unlinks its
    // node. The chain therefore always holds the entity's final component
    // values; materialization, emission, Clone, the placeholder checks and
    // placeholder resolution read it directly.

    // ── Pending entity materialization ─────────────────────────────────

    private void MaterializePending(int batchIdx)
    {
        var entity = _batchEntities[batchIdx];
        var count = _batchCompCounts[batchIdx];
        if (count == 0)
        {
            _world.MaterializeEmptyReservedEntity(entity);
            return;
        }

        ComponentType[]? pooledTypes = null;
        int[]? pooledOffsets = null;
        Span<ComponentType> types = count <= 64
            ? stackalloc ComponentType[count]
            : (pooledTypes = ArrayPool<ComponentType>.Shared.Rent(count)).AsSpan(0, count);
        Span<int> offsets = count <= 64
            ? stackalloc int[count]
            : (pooledOffsets = ArrayPool<int>.Shared.Rent(count)).AsSpan(0, count);
        try
        {
            var builder = new MaskBuilder();
            var current = _batchHeads[batchIdx];
            for (var i = 0; i < count; i++)
            {
                ref var component = ref _batchComps[current];
                types[i] = component.Type;
                offsets[i] = component.Offset;
                builder.SetBit(component.Type.Value);
                current = component.Next;
            }

            var archetype = ResolveArchetype(builder.ToMask(), types);

            unsafe
            {
                fixed (byte* ptr = _batchBuf)
                    _world.MaterializeReservedEntityRaw(entity, archetype, types, offsets, ptr);
            }
        }
        finally
        {
            if (pooledTypes is not null) ArrayPool<ComponentType>.Shared.Return(pooledTypes);
            if (pooledOffsets is not null) ArrayPool<int>.Shared.Return(pooledOffsets);
        }
    }

    // Materializes a run of consecutive batches whose chains hold the same
    // component types in the same order, sharing one archetype and column
    // lookup. Returns the run length, 0 when the next batch cannot extend a run,
    // or -1 when probes for this component count should be suppressed.
    private unsafe int MaterializeSimplePendingRun(int startBatch)
    {
        var componentCount = _batchCompCounts[startBatch];
        var nextBatch = startBatch + 1;
        if (nextBatch >= _pendingBatchCount ||
            _batchCanceled[nextBatch] ||
            _batchCompCounts[nextBatch] != componentCount)
            return 0;
        if (componentCount is <= 0 or > 512)
            return -1;

        Span<ComponentType> types = stackalloc ComponentType[componentCount];
        Span<int> columnIndices = stackalloc int[componentCount];
        Span<int> offsets = stackalloc int[componentCount];
        var builder = new MaskBuilder();
        var current = _batchHeads[startBatch];
        for (var typeIdx = componentCount - 1; typeIdx >= 0; typeIdx--)
        {
            ref var component = ref _batchComps[current];
            // High component ids do not fit the mask, so the mask is no unique key.
            if ((uint)component.Type.Value >= 512u)
                return -1;

            types[typeIdx] = component.Type;
            builder.SetBit(component.Type.Value);
            current = component.Next;
        }

        var mask = builder.ToMask();
        var runCount = 1;
        for (var batchIdx = nextBatch; batchIdx < _pendingBatchCount; batchIdx++)
        {
            if (_batchCanceled[batchIdx] ||
                _batchCompCounts[batchIdx] != componentCount ||
                !BatchChainMatchesTypes(batchIdx, types))
                break;
            runCount++;
        }

        if (runCount == 1)
            return -1;

        var archetype = ResolveArchetype(mask, types);
        for (var i = 0; i < componentCount; i++)
            columnIndices[i] = archetype.GetComponentIndexFast(types[i]);

        fixed (byte* bufPtr = _batchBuf)
        {
            var runEnd = startBatch + runCount;
            for (var batchIdx = startBatch; batchIdx < runEnd; batchIdx++)
            {
                current = _batchHeads[batchIdx];
                for (var typeIdx = componentCount - 1; typeIdx >= 0; typeIdx--)
                {
                    ref var component = ref _batchComps[current];
                    offsets[typeIdx] = component.Offset;
                    current = component.Next;
                }

                _world.MaterializeReservedEntityRawAtColumns(
                    _batchEntities[batchIdx], archetype, columnIndices, offsets, bufPtr);
            }
        }

        return runCount;
    }

    /// <summary>
    /// Materializes the pending batches for <see cref="Submit"/> (via
    /// <see cref="ApplyPrepared"/>), in batch order. Homogeneous runs share
    /// their materialization plan; other batches use <see cref="MaterializePending"/>.
    /// </summary>
    private void MaterializePendingBatches()
    {
        var batchIdx = 0;
        var blockedCount = -1;
        while (batchIdx < _pendingBatchCount)
        {
            if (_batchCanceled[batchIdx])
            {
                blockedCount = -1;
                batchIdx++;
                continue;
            }

            var count = _batchCompCounts[batchIdx];
            if (count != blockedCount)
            {
                blockedCount = -1;
                var probeResult = MaterializeSimplePendingRun(batchIdx);
                if (probeResult > 0)
                {
                    batchIdx += probeResult;
                    continue;
                }
                if (probeResult < 0)
                    blockedCount = count;
            }

            MaterializePending(batchIdx);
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
    /// True when the batch's chain holds exactly <paramref name="expectedTypes"/>
    /// in insertion order. Walking from the head (newest first) yields
    /// <c>expectedTypes[N-1], ..., expectedTypes[0]</c>.
    /// </summary>
    private bool BatchChainMatchesTypes(int batchIdx, ReadOnlySpan<ComponentType> expectedTypes)
    {
        var current = _batchHeads[batchIdx];
        for (var i = expectedTypes.Length - 1; i >= 0; i--)
        {
            ref var component = ref _batchComps[current];
            if (component.Type != expectedTypes[i]) return false;
            current = component.Next;
        }
        return true;
    }

    // ── Pending entities → FrameDelta ops ─────────────────────────────

    /// <summary>
    /// Writes the pending-entity ops of the frame (Reserve, then Create or
    /// Release) in wire order.
    /// </summary>
    private void EmitPendingEntities(FrameDelta delta)
    {
        if (_deferredEntities)
        {
            // Placeholder mode: all Reserves first, then all Creates, so Replay
            // maps every placeholder before it reads a Create payload that may
            // reference another placeholder of the same frame. A cancelled
            // placeholder never touched an allocator and emits nothing.
            for (var i = 0; i < _pendingBatchCount; i++)
            {
                if (!_batchCanceled[i])
                    delta.AddReserve(_batchEntities[i]);
            }

            for (var i = 0; i < _pendingBatchCount; i++)
            {
                if (!_batchCanceled[i])
                    EmitCreate(delta, i);
            }
            return;
        }

        // Real-id mode: one pass, Reserve then Create or Release per entity. A
        // cancelled id was reserved and released on this World, and the replica
        // mirrors both, so a later Create of the frame can reuse it.
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            var entity = _batchEntities[i];
            delta.AddReserve(entity);

            if (_batchCanceled[i])
                delta.AddRelease(entity);
            else
                EmitCreate(delta, i);
        }
    }

    private void EmitCreate(FrameDelta delta, int index)
    {
        // The wire lists a Create's components in ascending type id. The chain
        // is newest first, so filling from the back restores insertion order,
        // which is already sorted when components were added in type-id order.
        var count = _batchCompCounts[index];
        ArrayGrowth.EnsureLength(ref _createScratch, count, 16);
        var components = _createScratch.AsSpan(0, count);
        var current = _batchHeads[index];
        for (var i = count - 1; i >= 0; i--)
        {
            ref var component = ref _batchComps[current];
            components[i] = new ComponentSlice(component.Type, component.Offset, component.Size);
            current = component.Next;
        }

        SortByComponentType(components);
        delta.AddCreate(_batchEntities[index], components, _batchBuf);
    }

    private static void SortByComponentType(Span<ComponentSlice> components)
    {
        for (var i = 1; i < components.Length; i++)
        {
            var key = components[i];
            var j = i - 1;
            while (j >= 0 && components[j].Type.Value > key.Type.Value)
            {
                components[j + 1] = components[j];
                j--;
            }
            components[j + 1] = key;
        }
    }

    // ── Pending entity helpers ────────────────────────────────────────

    private void GrowPendingBatchFor(int entityId)
    {
        if (entityId < _pendingBatch.Length) return;

        // New slots start unmapped (-1), so grow by hand instead of Array.Resize.
        var next = new int[ArrayGrowth.NextLength(_pendingBatch.Length, entityId + 1, 64)];
        Array.Fill(next, -1);
        if (_pendingBatch.Length > 0)
            Array.Copy(_pendingBatch, next, _pendingBatch.Length);
        _pendingBatch = next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetPendingBatch(Entity entity, out int batchIdx)
    {
        if (entity == _lastCreated && _lastCreatedBatch >= 0)
        {
            batchIdx = _lastCreatedBatch;
            return true;
        }

        if (entity.Id < 0)
            return TryGetDeferredBatch(entity, out batchIdx);

        var id = entity.Id;
        if ((uint)(id - _pendingBatchMin) < (uint)(_pendingBatchMax - _pendingBatchMin) &&
            id < _pendingBatch.Length)
        {
            // Guard against a stale mapping: the batch must still hold this exact entity.
            batchIdx = _pendingBatch[id];
            if ((uint)batchIdx < (uint)_pendingBatchCount &&
                !_batchCanceled[batchIdx] && _batchEntities[batchIdx] == entity)
                return true;
        }
        batchIdx = -1;
        return false;
    }

    /// <summary>
    /// Finds the live batch of a placeholder created this frame. Cancelling a
    /// placeholder unmaps its seq (-1), so a mapped seq is never a cancelled batch.
    /// </summary>
    /// <remarks>
    /// Out of line on purpose: <see cref="TryGetPendingBatch"/> is inlined into
    /// every Add/Set/Remove/Destroy call site, and inlining this too used up the
    /// caller's budget, so later Adds in a create sequence became calls (Hero
    /// Attack about 4% slower). Real-id streams never reach it, and a placeholder
    /// just created takes the _lastCreated fast path first.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetDeferredBatch(Entity placeholder, out int batchIdx)
    {
        var seq = placeholder.Version;
        if ((uint)seq < (uint)_deferredSeq)
        {
            batchIdx = _pendingBatchDeferredArr[seq];
            Debug.Assert(batchIdx < 0 || !_batchCanceled[batchIdx], "A mapped placeholder seq points at a cancelled batch.");
            return batchIdx >= 0;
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
            if (id < _pendingBatch.Length)
            {
                var batchIdx = _pendingBatch[id];
                if (batchIdx >= 0)
                {
                    // Resync the release epoch only when it was in sync before
                    // this release: then this cancel (excluded from the slot
                    // check) is the only release since. Otherwise an earlier
                    // foreign release must stay visible to PreValidatePendingSlots.
                    var epochInSync = _submitEpoch == _world.ReservedReleaseEpoch;
                    _world.ReleaseReservedEntity(entity);
                    _pendingBatch[id] = -1;
                    _batchHeads[batchIdx] = -1;
                    _batchCompCounts[batchIdx] = 0;
                    _batchCanceled[batchIdx] = true;
                    _cancelledBatchCount++;
                    if (epochInSync)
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
                    _batchHeads[batchIdx] = -1;
                    _batchCompCounts[batchIdx] = 0;
                    _batchCanceled[batchIdx] = true;
                    _cancelledBatchCount++;
                }
            }
        }
    }

    // ── Batch buffer helpers ──────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WritePendingComponent<T>(int batchIdx, T component) where T : unmanaged
    {
        // Record-path probe: flag the frame if this value may contain a
        // placeholder ref (per-type static verdict; probe never throws). The
        // consume-time scan rejects flagged frames before any mutation.
        FlagFrameIfMayContainPlaceholder(component);
        WriteBatchComponent(batchIdx, component);
    }

    /// <summary>
    /// Sets the batch's value for <typeparamref name="T"/>: overwrites the
    /// type's node in place (last write wins) or appends a new one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteBatchComponent<T>(int batchIdx, in T component) where T : unmanaged
    {
        var type = Component<T>.ComponentType;
        var node = FindBatchComponent(batchIdx, type);
        if (node >= 0)
        {
            // Last write wins: overwrite the type's value in place.
            Unsafe.WriteUnaligned(ref _batchBuf[_batchComps[node].Offset], component);
            return;
        }

        var size = Unsafe.SizeOf<T>();
        var offset = ReserveBatchBufSpace(size);
        Unsafe.WriteUnaligned(ref _batchBuf[offset], component);
        CommitBatchComponent(batchIdx, type, offset, size);
    }

    private int FindBatchComponent(int batchIdx, ComponentType type)
    {
        var current = _batchHeads[batchIdx];
        while (current >= 0)
        {
            ref var component = ref _batchComps[current];
            if (component.Type == type)
                return current;
            current = component.Next;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReserveBatchBufSpace(int size)
    {
        if (_batchBufLen > int.MaxValue - size)
            ThrowBufferOverflow();
        ArrayGrowth.EnsureLength(ref _batchBuf, _batchBufLen + size, 4096);
        var offset = _batchBufLen;
        _batchBufLen += size;
        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CommitBatchComponent(int batchIdx, ComponentType type, int offset, int size)
    {
        ArrayGrowth.EnsureLength(ref _batchComps, _batchCompTotal + 1, 256);
        _batchComps[_batchCompTotal] = new BatchedComponent
        {
            Type = type,
            Offset = offset,
            Size = size,
            Next = _batchHeads[batchIdx],
        };
        _batchHeads[batchIdx] = _batchCompTotal;
        _batchCompTotal++;
        _batchCompCounts[batchIdx]++;
    }

    private void RemoveBatchComponent(int batchIdx, ComponentType type)
    {
        var previous = -1;
        var current = _batchHeads[batchIdx];
        while (current >= 0)
        {
            ref var component = ref _batchComps[current];
            if (component.Type == type)
            {
                if (previous < 0)
                    _batchHeads[batchIdx] = component.Next;
                else
                    _batchComps[previous].Next = component.Next;
                _batchCompCounts[batchIdx]--;
                return;
            }
            previous = current;
            current = component.Next;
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
