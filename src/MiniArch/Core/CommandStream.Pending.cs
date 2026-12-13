using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MiniArch.Core;

public sealed partial class CommandStream
{
    private ReadOnlySpan<ComponentSlice> Components(int index)
    {
        ref var batch = ref _batches[index];
        return _batchComps.AsSpan(batch.Start, batch.Count);
    }

    // ── Pending entity materialization ─────────────────────────────────

    // A materialization plan: one insertion shape (the first Count component types
    // in insertion order) resolved to its archetype and to the column
    // of each component. The arrays only grow, so plans that cycle through shapes of
    // different sizes stop allocating.
    private sealed class MaterializePlan
    {
        public ComponentType[] Types = [];
        public int[] Columns = [];
        public int Count = -1;
        public Archetype Archetype = null!;
    }

    // A frame usually creates a few entity shapes, in runs or interleaved; each
    // batch that matches a plan skips the mask build, archetype lookup
    // and column lookups. A miss rebuilds the plans in turn.
    private const int MaterializePlanCount = 4;
    private readonly MaterializePlan[] _materializePlans = CreateMaterializePlans();
    private int _nextMaterializePlan;

    private static MaterializePlan[] CreateMaterializePlans()
    {
        var plans = new MaterializePlan[MaterializePlanCount];
        for (var i = 0; i < plans.Length; i++)
            plans[i] = new MaterializePlan();
        return plans;
    }

    /// <summary>
    /// Materializes the pending batches for <see cref="Submit"/> (via
    /// <see cref="ApplyPrepared"/>), in batch order.
    /// </summary>
    private void MaterializePendingBatches()
    {
        for (var batchIdx = 0; batchIdx < _pendingBatchCount; batchIdx++)
        {
            if (_batches[batchIdx].Canceled)
                continue;

            var entity = _batches[batchIdx].Entity;
            var count = _batches[batchIdx].Count;
            if (count == 0)
            {
                _world.MaterializeEmptyReservedEntity(entity);
                continue;
            }

            var plan = GetMaterializePlan(batchIdx, count);
            var archetype = plan.Archetype;
            var row = _world.PlaceEntityInArchetype(entity, archetype);
            archetype.WritePendingRow(row, plan.Columns, Components(batchIdx), _batchBuf);
        }
    }

    // Returns the plan for this batch's insertion order. The search stays inline
    // and never reorders, so alternating shapes hit without a call; the rebuild
    // is out of line because inlining it (it reaches World.GetOrCreateArchetype)
    // used up the loop's inline budget and turned the column writes into calls.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private MaterializePlan GetMaterializePlan(int batchIdx, int count)
    {
        foreach (var plan in _materializePlans)
        {
            if (PlanMatches(plan, batchIdx, count))
                return plan;
        }
        return RebuildMaterializePlan(batchIdx, count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private MaterializePlan RebuildMaterializePlan(int batchIdx, int count)
    {
        var plan = _materializePlans[_nextMaterializePlan];
        _nextMaterializePlan = (_nextMaterializePlan + 1) % MaterializePlanCount;

        // Invalid until complete: a throwing archetype lookup must not leave
        // new types paired with the old archetype and columns.
        plan.Count = -1;
        if (plan.Types.Length < count)
        {
            plan.Types = new ComponentType[count];
            plan.Columns = new int[count];
        }

        var types = plan.Types.AsSpan(0, count);
        var builder = new MaskBuilder();
        var start = _batches[batchIdx].Start;
        for (var i = 0; i < count; i++)
        {
            ref var component = ref _batchComps[start + i];
            types[i] = component.Type;
            builder.SetBit(component.Type.Value);
        }

        var archetype = _world.GetOrCreateArchetype(builder.ToMask(), types);
        for (var i = 0; i < count; i++)
            plan.Columns[i] = archetype.GetComponentIndexFast(types[i]);
        plan.Archetype = archetype;
        plan.Count = count;
        return plan;
    }

    private bool PlanMatches(MaterializePlan plan, int batchIdx, int count)
    {
        if (plan.Count != count)
            return false;

        var types = plan.Types;
        var start = _batches[batchIdx].Start;
        for (var i = 0; i < count; i++)
        {
            ref var component = ref _batchComps[start + i];
            if (component.Type != types[i])
                return false;
        }
        return true;
    }

    [DoesNotReturn]
    private static void ThrowBufferOverflow()
    {
        throw new InvalidOperationException(
            "CommandStream batch buffer overflow: total pending component data " +
            "exceeds int.MaxValue. Reduce the number or size of batched components " +
            "per frame.");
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
                if (!_batches[i].Canceled)
                    delta.AddReserve(_batches[i].Entity);
            }

            for (var i = 0; i < _pendingBatchCount; i++)
            {
                if (!_batches[i].Canceled)
                    EmitCreate(delta, i);
            }
            return;
        }

        // Real-id mode: one pass, Reserve then Create or Release per entity. A
        // cancelled id was reserved and released on this World, and the replica
        // mirrors both, so a later Create of the frame can reuse it.
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            var entity = _batches[i].Entity;
            delta.AddReserve(entity);

            if (_batches[i].Canceled)
                delta.AddRelease(entity);
            else
                EmitCreate(delta, i);
        }
    }

    private void EmitCreate(FrameDelta delta, int index)
    {
        // Insertion order is commonly wire order. Never sort in place: the
        // stream remains editable and has a deterministic validation order.
        var components = Components(index);
        for (var i = 1; i < components.Length; i++)
        {
            if (components[i - 1].Type.Value < components[i].Type.Value) continue;
            ArrayGrowth.EnsureLength(ref _createScratch, components.Length, 16);
            var sorted = _createScratch.AsSpan(0, components.Length);
            components.CopyTo(sorted);
            SortByComponentType(sorted);
            components = sorted;
            break;
        }
        delta.AddCreate(_batches[index].Entity, components, _batchBuf);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PendingIndex(Entity entity)
    {
        if (_pendingBatchCount == 0) return -1;
        if (entity.Id == _lastCreated.Id && entity.Version == _lastCreated.Version) return _lastCreatedBatch;
        if (entity.Id < 0) return DeferredIndex(entity);
        var id = entity.Id;
        if (_deferredEntities || (uint)(id - _pendingBatchMin) >= (uint)(_pendingBatchMax - _pendingBatchMin))
            return -1;
        return FindReal(entity);
    }

    private int FindReal(Entity entity)
    {
        // Entries survive Clear: check the whole handle, including version.
        var i = _pendingBatch[entity.Id];
        if ((uint)i >= (uint)_pendingBatchCount) return -1;
        ref var batch = ref _batches[i];
        return !batch.Canceled && batch.Entity.Id == entity.Id && batch.Entity.Version == entity.Version ? i : -1;
    }

    // In deferred mode the sequence number is the batch index. Cancellation
    // does not reuse slots, and a stream never mixes the two modes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int DeferredIndex(Entity placeholder)
    {
        var i = placeholder.Version;
        return _deferredEntities && placeholder.Id == -1 && (uint)i < (uint)_pendingBatchCount
            && !_batches[i].Canceled ? i : -1;
    }

    /// <summary>
    /// Cancels the live pending batch <paramref name="batchIdx"/> that
    /// <see cref="PendingIndex"/> found for <paramref name="entity"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CancelPendingEntity(Entity entity, int batchIdx)
    {
        if (entity == _lastCreated)
            _lastCreatedBatch = -1;

        if (entity.Id >= 0)
        {
            // Resync the release epoch only when it was in sync before this
            // release: then this cancel (excluded from the slot check) is the
            // only release since. Otherwise an earlier foreign release must
            // stay visible to PreValidatePendingSlots.
            var epochInSync = _submitEpoch == _world.ReservedReleaseEpoch;
            _world.ReleaseReservedEntity(entity);
            if (epochInSync)
                _submitEpoch = _world.ReservedReleaseEpoch;
        }

        _batches[batchIdx].Count = 0;
        _batches[batchIdx].Canceled = true;
        _cancelledBatchCount++;
    }

    // ── Batch buffer helpers ──────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WritePendingComponent<T>(int batchIdx, in T component) where T : unmanaged
    {
        // Record-path probe: flag the frame if this value may contain a
        // placeholder ref (per-type static verdict; probe never throws). The
        // consume-time scan rejects flagged frames before any mutation.
        FlagFrameIfMayContainPlaceholder(component);
        WriteBatchComponent(batchIdx, component);
    }

    /// <summary>
    /// Overwrites the existing value (last write wins) or appends a new one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteBatchComponent<T>(int batchIdx, in T component) where T : unmanaged
    {
        var type = new ComponentType(StoreId<T>.Value);
        if ((_batches[batchIdx].TypeBits & (1UL << type.Value)) != 0)
        {
            var index = FindBatchComponent(batchIdx, type);
            if (index >= 0)
            {
                // Last write wins: overwrite the type's value in place.
                Unsafe.WriteUnaligned(ref _batchBuf[_batchComps[index].Offset], component);
                return;
            }
        }

        var size = Unsafe.SizeOf<T>();
        var offset = ReserveBatchBufSpace(size);
        Unsafe.WriteUnaligned(ref _batchBuf[offset], component);
        CommitBatchComponent(batchIdx, type, offset, size);
    }

    private int FindBatchComponent(int batchIdx, ComponentType type)
    {
        ref var batch = ref _batches[batchIdx];
        for (var i = batch.Start + batch.Count - 1; i >= batch.Start; i--)
            if (_batchComps[i].Type == type) return i;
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
        ref var batch = ref _batches[batchIdx];
        var index = batch.Start + batch.Count;
        if (index >= batch.Limit)
        {
            // Grow the newest batch one slot at a time. Older batches
            // (e.g. column-at-a-time writes) reserve room for more writes.
            if (index == _sliceEnd && batchIdx == _lastCreatedBatch)
            {
                ArrayGrowth.EnsureLength(ref _batchComps, index + 1, 256);
                _sliceEnd = index + 1;
            }
            else
            {
                index = ExtendRange(ref batch);
            }
        }
        _batchComps[index] = new ComponentSlice(type, offset, size);
        batch.Count++;
        batch.TypeBits |= 1UL << type.Value;
    }

    // An interleaved write has no room to grow in place. Reserve geometric
    // slack so even column-at-a-time recording is amortized linear.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ExtendRange(ref Batch batch)
    {
        var capacity = ArrayGrowth.NextLength(batch.Count, batch.Count + 1, 4);
        var start = _sliceEnd;
        var end = checked(start + capacity);
        ArrayGrowth.EnsureLength(ref _batchComps, end, 256);
        if (batch.Count != 0)
            Array.Copy(_batchComps, batch.Start, _batchComps, start, batch.Count);
        batch.Start = start;
        batch.Limit = end;
        _sliceEnd = end;
        return start + batch.Count;
    }

    private void RemoveBatchComponent(int batchIdx, ComponentType type)
    {
        var index = FindBatchComponent(batchIdx, type);
        if (index < 0) return;
        ref var batch = ref _batches[batchIdx];
        batch.Count--;
        var last = batch.Start + batch.Count;
        Array.Copy(_batchComps, index + 1, _batchComps, index, last - index);
        batch.Limit = Math.Max(batch.Limit, last + 1);
    }
}
