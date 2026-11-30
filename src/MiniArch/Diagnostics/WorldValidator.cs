using MiniArch.Core;

namespace MiniArch.Diagnostics;

/// <summary>
/// Static validator that checks a <see cref="World"/> for structural
/// invariant violations: entity slot and archetype row consistency,
/// free-list integrity and reservation accounting.
/// </summary>
/// <remarks>
/// Zero side-effects; all checks are read-only. Use in debug builds or
/// tests to catch corruption close to the mutation that caused it. Every
/// reported issue is an error; pending <c>CommandStream</c> reservations are
/// legal state and are not reported.
/// </remarks>
public static class WorldValidator
{
    [ThreadStatic] private static List<ValidationIssue>? _issues;
    [ThreadStatic] private static HashSet<(Archetype Archetype, int Row)>? _usedSlots;
    [ThreadStatic] private static HashSet<int>? _freeSeen;
    [ThreadStatic] private static HashSet<int>? _archSeen;

    /// <summary>
    /// Runs all validation checks on <paramref name="world"/> and returns
    /// a report of any issues found.
    /// </summary>
    public static ValidationResult Validate(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        world.AssertNotDisposed();

        var issues = _issues ??= [];
        issues.Clear();
        (_usedSlots ??= []).Clear();
        (_freeSeen ??= []).Clear();
        (_archSeen ??= []).Clear();

        CheckEntitySlots(world, issues);
        CheckFreeList(world, issues);
        CheckArchetypes(world, issues);

        return new ValidationResult(issues);
    }

    private static void CheckEntitySlots(World world, List<ValidationIssue> issues)
    {
        var records = world.EntityRecords;
        var usedSlots = _usedSlots!;

        for (var id = 0; id < records.Length; id++)
        {
            var rec = records[id];
            if (rec.Archetype is not { } arch)
                continue;

            if (rec.RowIndex < 0 || rec.RowIndex >= arch.EntityCount)
            {
                issues.Add(new ValidationIssue(ValidationCode.RecordRowMismatch,
                    $"Slot {id} (v{rec.Version}) points to row {rec.RowIndex} of archetype sig={arch.Signature}, which has {arch.EntityCount} row(s)."));
                continue;
            }

            var storedEntity = arch.GetEntities()[rec.RowIndex];
            if (storedEntity.Id != id || storedEntity.Version != rec.Version)
            {
                issues.Add(new ValidationIssue(ValidationCode.RecordRowMismatch,
                    $"Slot {id} (v{rec.Version}) points to row {rec.RowIndex}, which stores {storedEntity}."));
            }

            if (!usedSlots.Add((arch, rec.RowIndex)))
            {
                issues.Add(new ValidationIssue(ValidationCode.SlotCollision,
                    $"Slot {id} collides on (arch sig={arch.Signature}, row={rec.RowIndex})."));
            }
        }
    }

    private static void CheckFreeList(World world, List<ValidationIssue> issues)
    {
        var freeList = world.FreeList;
        var records = world.EntityRecords;
        var seenIds = _freeSeen!;

        for (var i = 0; i < freeList.Length; i++)
        {
            var id = freeList[i];

            if ((uint)id >= (uint)world.EntitySlotCount)
            {
                issues.Add(new ValidationIssue(ValidationCode.FreeListOutOfRange,
                    $"Recycled entity {id} has no entity slot."));
            }
            else if (records[id].IsOccupied)
            {
                issues.Add(new ValidationIssue(ValidationCode.FreeListOccupied,
                    $"Recycled entity {id} (v{records[id].Version}) is still occupied."));
            }
            else if (records[id].Version <= 0)
            {
                issues.Add(new ValidationIssue(ValidationCode.FreeListInvalidVersion,
                    $"Recycled entity {id} has invalid slot version {records[id].Version}."));
            }

            if (!seenIds.Add(id))
            {
                issues.Add(new ValidationIssue(ValidationCode.FreeListDuplicate,
                    $"Duplicate recycled entity ID {id} in free list."));
            }
        }
    }

    private static void CheckArchetypes(World world, List<ValidationIssue> issues)
    {
        var seenEntityIds = _archSeen!;
        var records = world.EntityRecords;

        // World.Archetypes never holds null, and GetEntities() is exactly
        // EntityCount rows long.
        foreach (var arch in world.Archetypes)
        {
            var entities = arch.GetEntities();
            for (var i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                if (!seenEntityIds.Add(entity.Id))
                {
                    issues.Add(new ValidationIssue(ValidationCode.DuplicateEntityId,
                        $"Entity {entity} appears in multiple archetypes."));
                }

                if ((uint)entity.Id >= (uint)records.Length)
                {
                    issues.Add(new ValidationIssue(ValidationCode.RecordRowMismatch,
                        $"Archetype sig={arch.Signature} row {i} stores {entity}, which has no entity slot."));
                    continue;
                }

                var record = records[entity.Id];
                if (record.Version != entity.Version ||
                    !ReferenceEquals(record.Archetype, arch) || record.RowIndex != i)
                {
                    issues.Add(new ValidationIssue(ValidationCode.RecordRowMismatch,
                        $"Archetype sig={arch.Signature} row {i} stores {entity}, but its entity slot points elsewhere."));
                }
            }
        }

        // Reservation accounting: slot count = occupied + free + reserved.
        var occupiedCount = 0;
        for (var i = 0; i < records.Length; i++)
        {
            if (records[i].IsOccupied) occupiedCount++;
        }
        var derivedReservedCount = world.EntitySlotCount - occupiedCount - world.FreeList.Length;
        if (derivedReservedCount != world.ReservedCount)
        {
            issues.Add(new ValidationIssue(ValidationCode.ReservedCountMismatch,
                $"ReservedCount={world.ReservedCount}, but EntitySlotCount={world.EntitySlotCount} - occupied({occupiedCount}) - free({world.FreeList.Length}) = {derivedReservedCount}."));
        }
    }
}
