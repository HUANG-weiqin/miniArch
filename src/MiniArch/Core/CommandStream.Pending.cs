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

    // A materialization plan: one chain shape (the first Count component types
    // in chain order, newest first) resolved to its archetype and to the column
    // of each node. The arrays only grow, so plans that cycle through shapes of
    // different sizes stop allocating.
    private sealed class MaterializePlan
    {
        public ComponentType[] Types = [];
        public int[] Columns = [];
        public int Count = -1;
        public Archetype Archetype = null!;
    }

    // Most recently used first. A frame usually creates a few entity shapes, in
    // runs or interleaved; each batch whose chain matches a recent plan skips
    // the mask build, archetype lookup and column lookups.
    private const int MaterializePlanCount = 4;
    private readonly MaterializePlan[] _materializePlans = CreateMaterializePlans();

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
    private unsafe void MaterializePendingBatches()
    {
        fixed (byte* buffer = _batchBuf)
        {
            for (var batchIdx = 0; batchIdx < _pendingBatchCount; batchIdx++)
            {
                if (_batchCanceled[batchIdx])
                    continue;

                var entity = _batchEntities[batchIdx];
                var count = _batchCompCounts[batchIdx];
                if (count == 0)
                {
                    _world.MaterializeEmptyReservedEntity(entity);
                    continue;
                }

                var plan = GetMaterializePlan(batchIdx, count);
                var archetype = plan.Archetype;
                var row = _world.PlaceEntityInArchetype(entity, archetype);
                var columns = plan.Columns;
                var current = _batchHeads[batchIdx];
                for (var i = 0; i < count; i++)
                {
                    ref var component = ref _batchComps[current];
                    archetype.WriteComponentRaw(columns[i], row, buffer + component.Offset);
                    current = component.Next;
                }
            }
        }
    }

    // Returns the plan for this batch's chain shape. Only the hit on the most
    // recent plan stays inline; inlining the search and the rebuild (which
    // reaches World.GetOrCreateArchetype) used up the loop's inline budget and
    // turned the column writes into calls.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private MaterializePlan GetMaterializePlan(int batchIdx, int count)
    {
        var first = _materializePlans[0];
        return PlanMatches(first, batchIdx, count)
            ? first
            : FindOrBuildMaterializePlan(batchIdx, count);
    }

    // Moves a matching older plan to the front, or rebuilds the least recently
    // used one for this shape.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private MaterializePlan FindOrBuildMaterializePlan(int batchIdx, int count)
    {
        var plans = _materializePlans;
        var index = 1;
        while (index < plans.Length && !PlanMatches(plans[index], batchIdx, count))
            index++;

        if (index == plans.Length)
        {
            index--;
            BuildMaterializePlan(plans[index], batchIdx, count);
        }

        var plan = plans[index];
        for (var i = index; i > 0; i--)
            plans[i] = plans[i - 1];
        plans[0] = plan;
        return plan;
    }

    private bool PlanMatches(MaterializePlan plan, int batchIdx, int count)
    {
        if (plan.Count != count)
            return false;

        var types = plan.Types;
        var current = _batchHeads[batchIdx];
        for (var i = 0; i < count; i++)
        {
            ref var component = ref _batchComps[current];
            if (component.Type != types[i])
                return false;
            current = component.Next;
        }
        return true;
    }

    private void BuildMaterializePlan(MaterializePlan plan, int batchIdx, int count)
    {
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
        var current = _batchHeads[batchIdx];
        for (var i = 0; i < count; i++)
        {
            ref var component = ref _batchComps[current];
            types[i] = component.Type;
            builder.SetBit(component.Type.Value);
            current = component.Next;
        }

        var archetype = _world.GetOrCreateArchetype(builder.ToMask(), types);
        for (var i = 0; i < count; i++)
            plan.Columns[i] = archetype.GetComponentIndexFast(types[i]);
        plan.Archetype = archetype;
        plan.Count = count;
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
}
