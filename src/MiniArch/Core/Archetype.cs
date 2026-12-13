using System.Numerics;
using System.Runtime.CompilerServices;

namespace MiniArch.Core;

/// <summary>
/// Stores entities for one signature in column-major <see cref="byte"/> storage.
/// </summary>
/// <remarks>
/// <b>Two storage modes</b>, switched automatically by <see cref="EnsureCapacity"/>:
/// <list type="bullet">
/// <item><b>Non-chunked</b> (small archetype): a single flat
/// <c>_data</c> buffer + <c>_entities</c> array of at most
/// <see cref="_segmentCapacity"/> rows. Doubles until the growth target
/// would exceed one segment, then promotes: the flat arrays grow to exactly
/// one segment and become segment 0, so no row is copied twice.</item>
/// <item><b>Chunked</b> (large archetype): a <see cref="Segment"/>[] where each
/// segment owns its own <c>Entities</c>/<c>Data</c> arrays of fixed size
/// <see cref="_segmentCapacity"/> (target ~2 MB per segment, rounded up to a
/// power of two so row resolution uses <c>SHR</c>/<c>AND</c> instead of
/// <c>DIV</c>). Promotion is one-way; <see cref="IsChunked"/> never reverts.</item>
/// </list>
/// Either way the rows form <see cref="ChunkCount"/> chunks: one per segment,
/// or the flat arrays as chunk 0. Global row <c>r</c> lives in chunk
/// <c>r &gt;&gt; shift</c> in both modes, because flat storage never holds more
/// than one segment of rows. <see cref="ChunkView"/> exposes one chunk per view.
/// </remarks>
internal sealed partial class Archetype
{
    // --- Storage (non-chunked mode) ---
    private Entity[] _entities;
    private byte[] _data;
    private int[] _columnByteOffsets;
    internal readonly int[] _elementSizes;
    private int _count;
    // Row capacity in both modes. Physical chunk count follows from this.
    private int _capacity;

    // --- Storage (chunked mode) ---
    private Segment[] _segments = null!;

    // Fixed entity capacity per segment (power of two), computed from component sizes once.
    // All segments share the same capacity so column byte offsets are identical.
    // _segmentBitShift and _segmentMask provide a SHR+AND hot path instead of DIV.
    private readonly int _segmentCapacity;
    private readonly int _segmentBitShift;
    private readonly int _segmentMask;

    // --- Archetype metadata ---
    private readonly Signature _signature;
    private readonly Type[] _componentTypes;
    // Indexed by component id. Structural operations need the stable column
    // index, typed reads need its byte offset in the current layout.
    private readonly Column[] _columns;
    private readonly record struct Column(int Index, int Offset);
    private Archetype?[] _addDestinationCache = Array.Empty<Archetype?>();
    private Archetype?[] _removeDestinationCache = Array.Empty<Archetype?>();

    // Shared only by the archetypes of one world. Keeping a ChunkView must
    // not keep the World (and every other archetype) alive.
    internal sealed class SegmentGrowth { internal long Count; }
    private readonly SegmentGrowth? _growth;

    internal Archetype(Signature signature, Type[] componentTypes, int capacity = 4, SegmentGrowth? growth = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        if (componentTypes.Length != signature.Count)
            throw new ArgumentException("Component type count must match signature count.", nameof(componentTypes));

        _growth = growth;
        _signature = signature;
        _componentTypes = componentTypes;
        _elementSizes = ComputeElementSizes(componentTypes);
        var segCap = ComputeSegmentEntityCapacity(componentTypes, _elementSizes);
        _segmentCapacity = segCap;
        _segmentBitShift = BitOperations.TrailingZeroCount((uint)segCap);
        _segmentMask = segCap - 1;
        // Flat storage never holds more than one segment; rows past it promote.
        _capacity = Math.Min(capacity, segCap);
        _entities = new Entity[_capacity];
        _columnByteOffsets = new int[_elementSizes.Length];
        _data = GC.AllocateArray<byte>(ComputeColumnLayout(_elementSizes, _capacity, _columnByteOffsets));
        var ids = signature.AsSpan(); // sorted
        _columns = ids.IsEmpty ? [] : new Column[ids[^1].Value + 1];
        Array.Fill(_columns, new Column(-1, -1));
        IndexColumns();
    }

    /// <summary>
    /// Gets the archetype signature.
    /// </summary>
    internal Signature Signature => _signature;

    /// <summary>
    /// Gets the entity count.
    /// </summary>
    internal int EntityCount => _count;

    /// <summary>
    /// Whether this archetype has switched to chunked (segmented) storage.
    /// </summary>
    internal bool IsChunked => _segments is not null;

    /// <summary>
    /// Gets the current physical capacity (maximum entities before resize).
    /// </summary>
    internal int Capacity => _capacity;

    /// <summary>
    /// Gets the component types that define this archetype's signature.
    /// </summary>
    internal IReadOnlyList<Type> ComponentTypes => _componentTypes;

    internal bool TryGetAddDestination(ComponentType component, out Archetype? destination) =>
        TryGetCached(_addDestinationCache, component, out destination);
    internal bool TryGetRemoveDestination(ComponentType component, out Archetype? destination) =>
        TryGetCached(_removeDestinationCache, component, out destination);

    /// <summary>
    /// Caches the transition between this archetype and
    /// <paramref name="withComponent"/> (this signature plus
    /// <paramref name="component"/>) in both directions: adding
    /// <paramref name="component"/> here leads there, removing it there leads here.
    /// </summary>
    internal void CacheEdge(ComponentType component, Archetype withComponent)
    {
        CacheWrite(ref _addDestinationCache, component, withComponent);
        CacheWrite(ref withComponent._removeDestinationCache, component, this);
    }

    private static bool TryGetCached(Archetype?[] cache, ComponentType component, out Archetype? destination)
    {
        var id = component.Value;
        if ((uint)id >= (uint)cache.Length) { destination = null; return false; }
        destination = cache[id];
        return destination is not null;
    }

    private static void CacheWrite(ref Archetype?[] cache, ComponentType component, Archetype destination)
    {
        var id = component.Value;
        if ((uint)id >= (uint)cache.Length) Array.Resize(ref cache, id + 1);
        cache[id] = destination;
    }

    // Target 2 MB per segment: large enough for L3 cache residency,
    // small enough that allocation and GC compaction are near-instant.
    private const int TargetSegmentBytes = 2 * 1024 * 1024;

    private static int ComputeSegmentEntityCapacity(Type[] componentTypes, int[] elementSizes)
    {
        var perEntity = ComputeAlignedPerEntitySize(elementSizes);
        if (perEntity > Array.MaxLength)
            ThrowEntityTooLarge(componentTypes, perEntity);

        return ComputeSegmentEntityCapacityForSize(perEntity);
    }

    internal static int ComputeSegmentEntityCapacityForSize(int perEntityBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(perEntityBytes);
        if (perEntityBytes > Array.MaxLength)
            throw new InvalidOperationException(
                $"Component storage requires {perEntityBytes} bytes per entity, " +
                $"which exceeds the maximum array element count of {Array.MaxLength}.");

        // Empty component list: no per-entity storage constraints, use large segment.
        if (perEntityBytes == 0)
            return 65536;

        // Both limits stay unsigned until after clamping. The target is at most
        // TargetSegmentBytes rows (one byte per row), far below 2^31.
        var target = BitOperations.RoundUpToPowerOf2(
            (uint)Math.Max(1, TargetSegmentBytes / perEntityBytes));
        var maxByArray = (uint)(Array.MaxLength / perEntityBytes);
        var safeByArray = 1u << BitOperations.Log2(maxByArray);
        return checked((int)Math.Min(target, safeByArray));
    }

    private static int ComputeAlignedPerEntitySize(int[] elementSizes)
    {
        var perEntity = 0;
        for (var i = 0; i < elementSizes.Length; i++)
        {
            var elemSize = elementSizes[i];
            perEntity = AlignUp(perEntity, Math.Min(elemSize, 8));
            perEntity += elemSize;
        }
        return perEntity;
    }

    private static void ThrowEntityTooLarge(Type[] componentTypes, int perEntity)
    {
        var sig = componentTypes.Length > 0
            ? string.Join(", ", Array.ConvertAll(componentTypes, t => t.Name))
            : "(empty)";
        throw new InvalidOperationException(
            $"Component storage exceeds .NET array limit. " +
            $"Archetype signature [{sig}] has per-entity size {perEntity} bytes, " +
            $"which exceeds the maximum array element count of {Array.MaxLength}. " +
            $"Reduce component sizes or split into smaller component types.");
    }

    // A segment stores no row count: see GetChunkRowCount.
    internal struct Segment
    {
        public Entity[] Entities;
        public byte[] Data;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetComponentIndex(ComponentType component, out int columnIndex)
    {
        var id = component.Value;
        if ((uint)id >= (uint)_columns.Length)
        {
            columnIndex = -1;
            return false;
        }
        columnIndex = _columns[id].Index;
        return columnIndex >= 0;
    }

    // A missing component has offset -1, both in holes and beyond the map.
    // Do not keep an offset across a structural change.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int OffsetOf(ComponentType component)
    {
        var id = component.Value;
        var map = _columns;
        return (uint)id < (uint)map.Length ? map[id].Offset : -1;
    }

    internal int GetComponentIndex(ComponentType component)
    {
        if (TryGetComponentIndex(component, out var columnIndex))
            return columnIndex;

        throw new ArgumentException($"Archetype does not contain component {component.Value}.", nameof(component));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetComponentIndexFast(ComponentType component) =>
        _columns[component.Value].Index;

    // Flat growth can move every column. Promotion reuses the final flat
    // layout, and all later segments have that same layout.
    private void IndexColumns()
    {
        var components = _signature.AsSpan();
        for (var i = 0; i < components.Length; i++)
            _columns[components[i].Value] = new Column(i, _columnByteOffsets[i]);
    }
}
