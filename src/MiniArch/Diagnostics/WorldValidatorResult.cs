using System.Collections.ObjectModel;

namespace MiniArch.Diagnostics;

/// <summary>
/// Outcome of <see cref="WorldValidator.Validate"/>. Check <see cref="IsValid"/> first,
/// then iterate <see cref="Issues"/> for details.
/// </summary>
public readonly struct ValidationResult
{
    /// <summary>True when no issues were found.</summary>
    public bool IsValid { get; }

    /// <summary>All detected issues (empty when <see cref="IsValid"/> is true).</summary>
    public ReadOnlyCollection<ValidationIssue> Issues { get; }

    internal ValidationResult(List<ValidationIssue> issues)
    {
        Issues = Array.AsReadOnly(issues.ToArray());
        IsValid = issues.Count == 0;
    }
}

/// <summary>The structural invariant a <see cref="ValidationIssue"/> reports as violated.</summary>
public enum ValidationCode
{
    /// <summary>
    /// An entity slot and an archetype row do not point at each other: the
    /// slot's row is out of range or stores another entity, or a row stores an
    /// entity whose slot is missing or points elsewhere.
    /// </summary>
    RecordRowMismatch,

    /// <summary>Two occupied entity slots point at the same archetype row.</summary>
    SlotCollision,

    /// <summary>A free-list entry is not an entity slot id.</summary>
    FreeListOutOfRange,

    /// <summary>A free-list entry names a slot that is still occupied.</summary>
    FreeListOccupied,

    /// <summary>A free-list entry names a slot whose version is not positive.</summary>
    FreeListInvalidVersion,

    /// <summary>The same slot id appears more than once in the free list.</summary>
    FreeListDuplicate,

    /// <summary>The same entity id is stored in more than one archetype row.</summary>
    DuplicateEntityId,

    /// <summary>
    /// The world's reserved-slot count does not equal the slot count minus
    /// occupied and free slots.
    /// </summary>
    ReservedCountMismatch,
}

/// <summary>A single violated invariant.</summary>
public readonly struct ValidationIssue
{
    /// <summary>The violated invariant.</summary>
    public ValidationCode Code { get; }

    /// <summary>Human-readable details naming the slots, rows or entities involved.</summary>
    public string Description { get; }

    internal ValidationIssue(ValidationCode code, string description)
    {
        Code = code;
        Description = description;
    }

    public override string ToString() => $"{Code}: {Description}";
}
