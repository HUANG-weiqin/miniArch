using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using MiniArch.Core;

namespace MiniArch;

public sealed partial class World
{
    // Below this count, Destroy falls back to individual Destroy calls.
    // The batch machinery (gen tracking, scratch arrays, archetype grouping)
    // costs ~0.4 us fixed; at R <= 8 that overhead exceeds the per-entity savings
    // from bulk storage operations. Both paths preserve input destroy order.
    internal const int SmallDestroyThreshold = 8;

    /// <summary>
    /// Creates an empty entity (no components). Use this when the component set
    /// is not known at creation time — add components afterward via
    /// <see cref="Add{T}"/>.
    /// </summary>
    public Entity CreateEmpty()
    {
        AssertNotDisposed();
        var archetype = GetOrCreateArchetype(Signature.Empty)!;
        return CreateInArchetype(archetype, out _);
    }

    /// <summary>
    /// Ensures entity metadata capacity.
    /// </summary>
    public void EnsureCapacity(int entityCapacity)
    {
        AssertNotDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(entityCapacity);

        if (_records.Length < entityCapacity)
        {
            Array.Resize(ref _records, entityCapacity);
        }
    }

    private void EnsureEntityCapacity(int requiredCount) =>
        ArrayGrowth.EnsureLength(ref _records, requiredCount, 0);

    /// <summary>
    /// Destroys only the specified entity.
    /// </summary>
    /// <remarks>
    /// <para><b>When to use:</b> destroying a single entity.</para>
    /// <para><b>When NOT to use:</b> destroying many entities — use
    /// <see cref="Destroy(ReadOnlySpan{Entity})"/> for batch optimization,
    /// or <see cref="Destroy(in QueryDescription)"/> for archetype-level teardown.</para>
    /// </remarks>
    public void Destroy(Entity entity)
    {
        AssertNotDisposed();

        DestroyAliveEntity(entity, RequireLocation(entity));
    }

    internal void DestroyIfAlive(Entity entity)
    {
        if (!TryGetLocation(entity, out var info))
            return;

        DestroyAliveEntity(entity, info);
    }

    private void DestroyAliveEntity(Entity entity, EntityRecord info)
    {
        BeginStructChange();
#if DEBUG
        try
        {
#endif
        DestroySingle(entity, info);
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
    /// Destroys multiple entities in one structural batch. Stale/dead handles are skipped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The destroy order is identical to running <c>if (world.IsAlive(e)) world.Destroy(e)</c>
    /// for each supplied entity: duplicates are ignored after their first destruction,
    /// and free-list order is preserved. Storage removal
    /// is then grouped per archetype so full-archetype clears use <c>ResetCount</c> and partial
    /// clears use unordered hole-fill compaction.
    /// </para>
    /// <para><b>When to use:</b> you have a batch of entity handles to destroy and want the
    /// grouped storage work. Performance depends on density and scratch warmup. To destroy every
    /// entity of the matching archetypes, use <see cref="Destroy(in QueryDescription)"/>.</para>
    /// </remarks>
    public void Destroy(ReadOnlySpan<Entity> entities)
    {
        AssertNotDisposed();
        var length = entities.Length;
        if (length == 0)
        {
            return;
        }

        // Small batches: skip the collection/grouping machinery and destroy
        // individually. Both paths preserve the same free-list order.
        if (length <= SmallDestroyThreshold)
        {
            // The input may come directly from ChunkView.GetEntities(). Each
            // Destroy can swap-remove into that backing array, so snapshot the
            // handles before the first structural mutation.
            Span<Entity> stableEntities = stackalloc Entity[length];
            entities.CopyTo(stableEntities);
            foreach (var entity in stableEntities)
                DestroyIfAlive(entity);
            return;
        }

        BeginDestroyCollection(Math.Min(length, _entitySlotCount));
        try
        {
            for (var i = 0; i < length; i++)
            {
                CollectDestroyTargetIfAlive(entities[i]);
            }

            DestroyCollectedEntities();
        }
        catch
        {
            _destroyOrderScratch.Clear();
            throw;
        }
    }

    /// <summary>
    /// Destroys all entities matching <paramref name="description"/> by clearing their archetypes.
    /// </summary>
    /// <remarks>
    /// Entities in matching archetypes have their versions advanced and IDs recycled
    /// in query order, then each archetype is reset in one step. No per-entity
    /// validation or grouping is performed.
    /// </remarks>
    public void Destroy(in QueryDescription description)
    {
        AssertNotDisposed();

        var query = GetOrCreateQueryCache(in description);
        var archetypes = query.GetArchetypeSpan();
        if (archetypes.Length == 0)
            return;

        // Single pass: count total entities for free-list capacity
        var totalKill = 0;
        for (var i = 0; i < archetypes.Length; i++)
            totalKill += archetypes[i].EntityCount;

        if (totalKill == 0)
            return;

        EnsureFreeIdCapacity(_freeIdCount + totalKill);

        foreach (var archetype in archetypes)
        {
            for (var chunk = 0; chunk < archetype.ChunkCount; chunk++)
                KillEntityRecords(archetype.GetChunkEntities(chunk));
            archetype.ResetCount();
        }
    }

    /// <summary>
    /// Returns whether an entity is alive. Returns false after Dispose (a
    /// disposed World has no entities) instead of throwing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(Entity entity) => TryGetLocation(entity, out _);

    /// <summary>
    /// Copies the record of a live entity. The single liveness check: the id
    /// is a created slot, the slot is occupied and the versions match. It does
    /// not check disposal: a disposed World has no slots, so nothing is found.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetLocation(Entity entity, out EntityRecord record)
    {
        if ((uint)entity.Id >= (uint)_entitySlotCount)
        {
            record = default;
            return false;
        }

        // _entitySlotCount <= _records.Length, so the slot is in the array.
        record = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_records), entity.Id);
        return record.IsOccupied && record.Version == entity.Version;
    }

    /// <summary>
    /// <see cref="TryGetLocation"/> for callers that require a live entity:
    /// throws <see cref="InvalidOperationException"/> when it is not.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityRecord RequireLocation(Entity entity)
    {
        if (!TryGetLocation(entity, out var record))
            ThrowNotAlive(entity);
        return record;
    }

    // Cold path of RequireLocation: works out which liveness check failed.
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowNotAlive(Entity entity)
    {
        if ((uint)entity.Id >= (uint)_entitySlotCount)
        {
            throw new InvalidOperationException(
                $"Entity {entity} does not exist: id {entity.Id} is outside the {_entitySlotCount} created slots. " +
                "It was never created, or the handle is corrupt.");
        }

        var current = _records[entity.Id];
        if (!current.IsOccupied)
        {
            throw new InvalidOperationException(
                $"Entity {entity} is no longer alive: slot {entity.Id} is empty. " +
                "It was destroyed, or it is a CommandStream reservation that has not been submitted.");
        }

        throw new InvalidOperationException(
            $"Entity {entity} is no longer alive: slot {entity.Id} now holds version {current.Version}. " +
            "The handle is stale: the entity was destroyed and its slot reused.");
    }

    /// <summary>
    /// Record read without the occupancy/version check; disposal and the id
    /// range are still checked. Callers are the <c>ComponentStore&lt;T&gt;</c>
    /// preflight and apply loops, which run after consume-time stale pruning
    /// and before any destroy of the frame, so every entity read here is alive.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal EntityRecord GetRecordFast(Entity entity)
    {
        AssertNotDisposed();
        if ((uint)entity.Id >= (uint)_entitySlotCount)
            throw new InvalidOperationException(
                $"GetRecordFast: id {entity.Id} out of range [0, {_entitySlotCount}).");
        ref var data = ref MemoryMarshal.GetArrayDataReference(_records);
        return Unsafe.Add(ref data, entity.Id);
    }

    private void DestroySingle(Entity entity, EntityRecord info)
    {
        // Reserve the free-list slot before touching storage, like the batch paths.
        EnsureFreeIdCapacity(_freeIdCount + 1);
        info.Archetype!.RemoveAt(info.RowIndex, _records);
        KillEntityRecord(entity);
    }

    /// <summary>
    /// Destroys each live entity of <paramref name="entities"/> in order, with the
    /// same result as <see cref="DestroyIfAlive"/> on each: the same free-list
    /// order and the same live rows in every archetype.
    /// </summary>
    /// <remarks>
    /// Each swap-remove moves only the entity column and records. A row moved
    /// into a hole gets its component bytes once at the end, from the row its
    /// entity held before this call, and not at all when that entity is
    /// destroyed later in the call, so emptying an archetype copies nothing.
    /// The source rows stay intact until then: bytes only ever move down from
    /// the last row, so a source row is at or past its archetype's final count,
    /// and nothing below that count is written before the copies. Up to
    /// <see cref="SmallDestroyThreshold"/> handles are destroyed one by one,
    /// without the slot-sized marks.
    /// </remarks>
    internal void DestroyEachIfAlive(ReadOnlySpan<Entity> entities)
    {
        if (entities.Length <= SmallDestroyThreshold)
        {
            foreach (var entity in entities)
                DestroyIfAlive(entity);
            return;
        }

        // Reserve everything first: nothing may throw once rows start moving.
        EnsureFreeIdCapacity(_freeIdCount + entities.Length);
        ArrayGrowth.EnsureLength(ref _destroyMovedEntities, entities.Length, 0);
        ArrayGrowth.EnsureLength(ref _destroyMovedFromRows, entities.Length, 0);
        var movedGen = NextDestroyGeneration();
        var movedCount = 0;

        BeginStructChange();
        for (var i = 0; i < entities.Length; i++)
        {
            var entity = entities[i];
            if (!TryGetLocation(entity, out var info))
                continue;

            var archetype = info.Archetype!;
            var lastRow = archetype.EntityCount - 1;
            var moved = archetype.RemoveAt(info.RowIndex, _records, moveData: false);
            if (moved != default && _destroyVisitedGen[moved.Id] != movedGen)
            {
                // First move of this entity: lastRow is still where its bytes are.
                _destroyVisitedGen[moved.Id] = movedGen;
                _destroyMovedEntities[movedCount] = moved;
                _destroyMovedFromRows[movedCount] = lastRow;
                movedCount++;
            }
            KillEntityRecord(entity);
        }

        for (var i = 0; i < movedCount; i++)
        {
            if (TryGetLocation(_destroyMovedEntities[i], out var info))
                info.Archetype!.CopyRow(_destroyMovedFromRows[i], info.RowIndex);
        }
        EndStructChange();
    }

    private void BeginDestroyCollection(int candidateCapacity)
    {
        _destroyOrderScratch.Clear();
        _destroyOrderScratch.EnsureCapacity(candidateCapacity);
        NextDestroyGeneration();
    }

    // Starts a new marking pass over _destroyVisitedGen (one per destroy call).
    private int NextDestroyGeneration()
    {
        ArrayGrowth.EnsureLength(ref _destroyVisitedGen, _entitySlotCount, 0);
        if (++_destroyCurrentGen == 0)
        {
            Array.Clear(_destroyVisitedGen);
            _destroyCurrentGen = 1;
        }
        return _destroyCurrentGen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsMarkedForDestroy(int entityId)
    {
        return (uint)entityId < (uint)_destroyVisitedGen.Length &&
               _destroyVisitedGen[entityId] == _destroyCurrentGen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkForDestroy(int entityId)
    {
        if ((uint)entityId < (uint)_destroyVisitedGen.Length)
        {
            _destroyVisitedGen[entityId] = _destroyCurrentGen;
        }
    }

    private void CollectDestroyTargetIfAlive(Entity entity)
    {
        if (!IsAlive(entity))
        {
            return;
        }

        if (IsMarkedForDestroy(entity.Id))
        {
            return;
        }

        MarkForDestroy(entity.Id);
        _destroyOrderScratch.Add(entity);
    }

    private void DestroyCollectedEntities()
    {
        // NOTE: O(N × groupCount) scan. In practice groupCount is 1-3 (entities
        // cluster in shared archetypes). At 100K entities × 1K archetypes this is
        // ~10ms —acceptable for batch destroy (level unload, world reset).
        // A Dictionary<Archetype,int> fallback (threshold 128) was evaluated but
        // rejected: the code complexity of a mid-loop switch to Dictionary isn't
        // worth the rare worst case. See .knowledge/kb-hardening-roadmap.md §M2.1.
        var destroyCount = _destroyOrderScratch.Count;
        if (destroyCount == 0)
        {
            _destroyOrderScratch.Clear();
            return;
        }

        EnsureDestroyBatchCapacity(destroyCount);

        var groupArchetypes = _destroyGroupArchetypes;
        var groupCounts = _destroyGroupCounts;
        var groupFirstCandidateIndices = _destroyGroupFirstCandidate;
        var candidateNextIndices = _destroyCandidateNext;
        var candidateRows = _destroyCandidateRows;
        var compactRows = _destroyCompactRows;
        var fullGroups = _destroyFullGroups;
        var groupCount = 0;

        for (var i = 0; i < destroyCount; i++)
        {
            var entity = _destroyOrderScratch[i];
            // Collection verified liveness; only scratch changed before grouping.
            ref readonly var info = ref _records[entity.Id];
            var archetype = info.Archetype!;

            // Linear scan: groupCount is typically 1-3, so this beats a Dictionary
            // and allocates nothing.
            var groupIndex = -1;
            for (var j = 0; j < groupCount; j++)
            {
                if (ReferenceEquals(groupArchetypes[j], archetype))
                {
                    groupIndex = j;
                    break;
                }
            }
            if (groupIndex < 0)
            {
                groupIndex = groupCount++;
                groupArchetypes[groupIndex] = archetype;
                groupCounts[groupIndex] = 0;
                groupFirstCandidateIndices[groupIndex] = -1;
            }

            groupCounts[groupIndex]++;
            candidateRows[i] = info.RowIndex;
            candidateNextIndices[i] = groupFirstCandidateIndices[groupIndex];
            groupFirstCandidateIndices[groupIndex] = i;
        }

        var maxCompactionRows = 0;
        for (var i = 0; i < groupCount; i++)
        {
            var rowCount = groupArchetypes[i].EntityCount;
            if (groupCounts[i] != rowCount && !UseSparseDestroy(groupCounts[i], rowCount))
                maxCompactionRows = Math.Max(maxCompactionRows, rowCount);
        }
        if (_destroyRowMarks.Length < maxCompactionRows)
            Array.Resize(ref _destroyRowMarks, maxCompactionRows);

        EnsureFreeIdCapacity(_freeIdCount + destroyCount);
        MarkAndResetFullyDestroyedArchetypes(
            groupArchetypes.AsSpan(0, groupCount),
            groupCounts.AsSpan(0, groupCount),
            fullGroups.AsSpan(0, groupCount));

        CompactPartiallyDestroyedArchetypes(
            groupArchetypes.AsSpan(0, groupCount),
            groupCounts.AsSpan(0, groupCount),
            groupFirstCandidateIndices.AsSpan(0, groupCount),
            candidateNextIndices,
            candidateRows,
            fullGroups.AsSpan(0, groupCount),
            compactRows);

        KillEntityRecords(CollectionsMarshal.AsSpan(_destroyOrderScratch));

        // Group slots are rewritten before they are read, and archetypes live as
        // long as the World, so the scratch keeps its references.
        _destroyOrderScratch.Clear();
    }

    private static bool UseSparseDestroy(int removeCount, int entityCount) =>
        (long)removeCount * 5 < entityCount;

    private static void MarkAndResetFullyDestroyedArchetypes(
        ReadOnlySpan<Archetype> groupArchetypes,
        ReadOnlySpan<int> groupCounts,
        Span<bool> fullGroups)
    {
        for (var i = 0; i < groupArchetypes.Length; i++)
        {
            var archetype = groupArchetypes[i];
            var isFullGroup = groupCounts[i] == archetype.EntityCount;
            fullGroups[i] = isFullGroup;
            if (isFullGroup)
            {
                archetype.ResetCount();
            }
        }
    }

    private void CompactPartiallyDestroyedArchetypes(
        ReadOnlySpan<Archetype> groupArchetypes,
        ReadOnlySpan<int> groupCounts,
        ReadOnlySpan<int> groupFirstCandidateIndices,
        int[] candidateNextIndices,
        int[] candidateRows,
        ReadOnlySpan<bool> fullGroups,
        int[] compactRows)
    {
        for (var groupIndex = 0; groupIndex < groupArchetypes.Length; groupIndex++)
        {
            if (fullGroups[groupIndex])
            {
                continue;
            }

            var archetype = groupArchetypes[groupIndex];
            var entityCount = archetype.EntityCount;
            var removeCount = groupCounts[groupIndex];

            // Sparse: per-entity RemoveAt using current entity record lookups.
            // O(R) — no archetype scan, no sort. Each RemoveAt is an O(1)
            // swap-remove that also updates the moved entity's record, so a
            // later candidate's row is read fresh from its record.
            //
            // Crossover at R ≈ M/5: per-entity costs R×~40 cycles (RemoveAt +
            // record lookup + update), dense scan costs M×~2 cycles + R×~30.
            // 40R = 2M + 30R → R = M/5.
            if (UseSparseDestroy(removeCount, entityCount))
            {
                for (var ci = groupFirstCandidateIndices[groupIndex]; ci >= 0; ci = candidateNextIndices[ci])
                    archetype.RemoveAt(_records[_destroyOrderScratch[ci].Id].RowIndex, _records);
                continue;
            }

            // Dense: single-pass hole-fill compact. O(M) scan.
            var rowCount = 0;
            for (var candidateIndex = groupFirstCandidateIndices[groupIndex]; candidateIndex >= 0; candidateIndex = candidateNextIndices[candidateIndex])
            {
                compactRows[rowCount++] = candidateRows[candidateIndex];
            }

            var markGen = NextDestroyRowMarkGen();
            archetype.CompactRemoveRows(compactRows.AsSpan(0, rowCount), _destroyRowMarks, markGen, _records);
        }
    }

    private int NextDestroyRowMarkGen()
    {
        if (++_destroyRowMarkGen == 0)
        {
            Array.Clear(_destroyRowMarks);
            _destroyRowMarkGen = 1;
        }

        return _destroyRowMarkGen;
    }

    // Ends the slot's current life: resets the record to unoccupied, advances
    // the version and pushes the id on the free list. Callers reserve the
    // free-list capacity (EnsureFreeIdCapacity) before they mutate storage, so
    // nothing allocates after the first mutation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void KillEntityRecord(Entity entity) =>
        KillRecord(_records, _freeIds, ref _freeIdCount, entity);

    // The free count stays in a local across the loop: the record write goes
    // through a byref, after which the JIT would reload every field.
    private void KillEntityRecords(ReadOnlySpan<Entity> entities)
    {
        var records = _records;
        var freeIds = _freeIds;
        var freeCount = _freeIdCount;
        foreach (var entity in entities)
            KillRecord(records, freeIds, ref freeCount, entity);
        _freeIdCount = freeCount;
    }

    // Free-id capacity is reserved by the caller.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void KillRecord(EntityRecord[] records, int[] freeIds, ref int freeCount, Entity entity)
    {
        ref var record = ref records[entity.Id];
        record = default;
        record.Version = NextEntityVersion(entity);
        freeIds[freeCount++] = entity.Id;
    }

    private Entity CreateInArchetype(Archetype archetype, out int rowIndex)
    {
        // Storage growth can allocate and copy. Complete it before consuming an
        // entity id so a preparation failure cannot expose a half-created record.
        archetype.EnsureCapacity(archetype.EntityCount + 1);
        Entity entity;
        BeginStructChange();
#if DEBUG
        try
        {
#endif
        var id = AcquireEntityId(out var version);
        entity = new Entity(id, version);
        rowIndex = archetype.AddEntity(entity);
        ref var record = ref _records[id];
        record.Archetype = archetype;
        record.RowIndex = rowIndex;
#if DEBUG
        }
        finally
        {
            EndStructChange();
        }
#else
        EndStructChange();
#endif
        return entity;
    }

    // Takes the most recently freed id (LIFO) or appends a fresh slot.
    private int AcquireEntityId(out int version)
    {
        if (_freeIdCount > 0)
        {
            var recycledId = _freeIds[--_freeIdCount];
            version = _records[recycledId].Version;
            return recycledId;
        }

        var id = _entitySlotCount;
        EnsureEntityCapacity(_entitySlotCount + 1);
        _records[_entitySlotCount] = new EntityRecord { Version = 1 };
        _entitySlotCount++;
        version = 1;
        return id;
    }

    private void EnsureFreeIdCapacity(int required) =>
        ArrayGrowth.EnsureLength(ref _freeIds, required, 4);

    /// <summary>
    /// Moves the free-list entry of slot <c>id</c> at <paramref name="expectedVersion"/>
    /// to the end, keeping the order of the other entries. A no-op when that slot
    /// generation is not on the free list (for example, the slot was reused).
    /// </summary>
    /// <remarks>
    /// <see cref="CommandStream.Submit"/> uses it to align the free-list order of
    /// cancelled pending entities with the batch-order Release ops emitted in the
    /// wire (B6 in <c>kb-code-review-findings.md</c>). Cost: see
    /// <see cref="TryRemoveFromFreeList"/>.
    /// </remarks>
    internal void RepushFreeEntry(int id, int expectedVersion)
    {
        if (TryRemoveFromFreeList(new Entity(id, expectedVersion)))
            _freeIds[_freeIdCount++] = id; // the removal left room
    }

    /// <summary>
    /// Reserves an entity id for a <see cref="CommandStream"/> create or a replayed
    /// placeholder: takes the next id from the allocator and counts it as reserved
    /// until it is materialized or released. Single-threaded like every World write.
    /// </summary>
    internal Entity ReserveEntity()
    {
        var id = AcquireEntityId(out var version);
        _reservedCount++;
        return new Entity(id, version);
    }

    internal void ReleaseReservedEntity(Entity entity)
    {
        if (!TryReleaseReserved(entity))
            ThrowNotReserved(entity);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotReserved(Entity entity)
    {
        throw new InvalidOperationException(
            $"Entity {entity} is not a reserved entity: it was never reserved, " +
            "or it has already been materialized or released.");
    }

    /// <summary>
    /// Releases a reservation: when <paramref name="entity"/> matches an unoccupied
    /// slot at its current version, the slot goes back to the free list with the
    /// next version. Returns false otherwise (alive, already released, or stale),
    /// so cleanup paths can call it without knowing the entity's state.
    /// </summary>
    /// <remarks>
    /// A reserved record is always unoccupied with the reserved version, so the
    /// release is exactly <see cref="KillEntityRecord"/>. The check cannot tell a
    /// reservation from a free slot addressed at its next, not yet issued version;
    /// callers pass only handles that were reserved.
    /// </remarks>
    internal bool TryReleaseReserved(Entity entity)
    {
        if (!IsSlotReserved(entity))
            return false;

        EnsureFreeIdCapacity(_freeIdCount + 1);
        KillEntityRecord(entity);
        _reservedCount--;
        ReservedReleaseEpoch++;
        return true;
    }

    private void EnsureDestroyBatchCapacity(int count)
    {
        // Each group needs at least one candidate and one existing archetype.
        var groupCapacity = Math.Min(count, _archetypes.Count);
        if (_destroyGroupArchetypes.Length < groupCapacity)
        {
            var newLen = ArrayGrowth.NextLength(_destroyGroupArchetypes.Length, groupCapacity, 16);

            Array.Resize(ref _destroyGroupArchetypes, newLen);
            Array.Resize(ref _destroyGroupCounts, newLen);
            Array.Resize(ref _destroyGroupFirstCandidate, newLen);
            Array.Resize(ref _destroyFullGroups, newLen);
        }

        if (_destroyCandidateNext.Length < count)
        {
            var newLen = ArrayGrowth.NextLength(_destroyCandidateNext.Length, count, 16);

            Array.Resize(ref _destroyCandidateNext, newLen);
            Array.Resize(ref _destroyCandidateRows, newLen);
            Array.Resize(ref _destroyCompactRows, newLen);
        }
    }

    /// <summary>
    /// Reserves a real-id Replay endpoint. Only two allocator states accept it:
    /// a free-list slot with the same version, or the next fresh slot at
    /// version 1. Anything else (including a slot already reserved on this
    /// world) fails before any allocator mutation.
    /// </summary>
    private void EnsureReplayReservation(Entity entity)
    {
        if ((uint)entity.Id < (uint)_entitySlotCount &&
            !_records[entity.Id].IsOccupied &&
            _records[entity.Id].Version == entity.Version &&
            TryRemoveFromFreeList(entity))
        {
            _reservedCount++;
            return;
        }

        if (entity.Id == _entitySlotCount && entity.Version == 1)
        {
            ReserveReplayFreshSlot(entity);
            _reservedCount++;
            return;
        }

        throw new InvalidOperationException(
            $"Replay failed: entity {entity} cannot be reserved from the target world's current allocator state; " +
            "it is neither a matching free slot nor the next fresh slot. The source and target worlds may be " +
            "out of sync, or the slot is an outstanding reservation on the target: a real-id producer applies " +
            "its own frame with Submit, not Replay.");
    }

    private void ReserveReplayFreshSlot(Entity entity)
    {
        EnsureEntityCapacity(entity.Id + 1);
        _records[entity.Id] = new EntityRecord { Version = entity.Version };
        _entitySlotCount = entity.Id + 1;
    }

    /// <summary>
    /// Removes the free-list entry of <paramref name="entity"/>'s slot when that
    /// slot is free at exactly the handle's version; returns whether it did.
    /// </summary>
    /// <remarks>
    /// Survivors are shifted left (not swap-removed) to keep free-list order:
    /// <see cref="AcquireEntityId"/> pops from the end (LIFO), so a swap-remove
    /// would reorder survivors and make Replay's free list diverge from Submit's
    /// when Reserve and Release interleave within one frame (cancelled pending
    /// entities). The scan starts at the tail because the usual target is the
    /// entry pushed last.
    /// <para/>
    /// <b>Cost:</b> O(free count) scan plus shift, paid once per replayed Reserve
    /// op or realigned cancel; realistic per-frame counts stay below 1000. A
    /// Dictionary index was rejected because it would tax every push and pop.
    /// See .knowledge/kb-hardening-roadmap.md §M2.3.
    /// </remarks>
    private bool TryRemoveFromFreeList(Entity entity)
    {
        if ((uint)entity.Id >= (uint)_entitySlotCount || _records[entity.Id].Version != entity.Version)
            return false;

        // Usual case first: the slot was pushed last (Submit reserves by popping
        // the tail), so no survivors need shifting.
        var last = _freeIdCount - 1;
        if (last >= 0 && _freeIds[last] == entity.Id)
        {
            _freeIdCount = last;
            return true;
        }

        for (var i = last - 1; i >= 0; i--)
        {
            if (_freeIds[i] != entity.Id)
                continue;

            _freeIdCount--;
            Array.Copy(_freeIds, i + 1, _freeIds, i, _freeIdCount - i);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns <c>entity.Version + 1</c>, wrapping to 1 on overflow past <see cref="int.MaxValue"/>.
    /// </summary>
    internal static int NextEntityVersion(Entity entity)
    {
        return entity.Version == int.MaxValue ? 1 : entity.Version + 1;
    }

}
