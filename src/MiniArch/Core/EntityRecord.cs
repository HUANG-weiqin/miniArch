namespace MiniArch.Core;

/// <summary>
/// Entity metadata: Archetype(8) + RowIndex(4) + Version(4) = 16 bytes, four
/// per 64-byte cache line, so iterating <c>_records</c> is cache-dense.
/// RowIndex is the archetype-global row; chunked storage derives
/// (segment, local row) from it by shift/mask (Archetype.GetSegmentAndLocal),
/// so no segment index is stored.
/// </summary>
internal struct EntityRecord
{
    public Archetype? Archetype; // null = unoccupied
    public int RowIndex;
    public int Version;

    public readonly bool IsOccupied => Archetype is not null;
}
