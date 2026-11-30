using System.Diagnostics;
using System.Runtime.CompilerServices;
using MiniArch.Core;

namespace MiniArch;

/// <summary>
/// Public view of one chunk of an archetype for batch component access: a
/// segment of a chunked archetype, or the whole storage of a small one.
/// Supports slicing for intra-chunk parallelism in <see cref="Query.ForEachChunkParallel"/>.
/// </summary>
/// <remarks>
/// <b>Do not retain a <see cref="ChunkView"/> (or any span obtained from it)
/// across a structural change</b> (Add/Remove/Create/Destroy on any entity in
/// the same <see cref="World"/>). Structural changes may move entities between
/// archetypes or grow their storage, invalidating the internal row mapping.
/// Re-query each frame after all structural changes are applied.
/// </remarks>
public readonly struct ChunkView
{
    private readonly Core.Archetype _archetype;
    private readonly int _chunkIndex;
    private readonly int _startRow;     // row offset, 0 for full views
    private readonly int _rowCount;     // -1 = use full count

    internal ChunkView(Core.Archetype archetype, int chunkIndex)
    {
        _archetype = archetype;
        _chunkIndex = chunkIndex;
        _startRow = 0;
        _rowCount = -1;
        AssertValid();
    }

    private ChunkView(Core.Archetype archetype, int chunkIndex, int startRow, int rowCount)
    {
        _archetype = archetype;
        _chunkIndex = chunkIndex;
        _startRow = startRow;
        _rowCount = rowCount;
        AssertValid();
    }

    [Conditional("DEBUG")]
    private void AssertValid()
    {
        Debug.Assert(_archetype is not null);
        Debug.Assert((uint)_chunkIndex < (uint)_archetype.ChunkCount,
            $"Chunk index {_chunkIndex} is outside the archetype's {_archetype.ChunkCount} chunk(s).");
        Debug.Assert(_rowCount >= -1);
        Debug.Assert(_startRow >= 0);
    }

    /// <summary>Gets the backing archetype.</summary>
    internal Core.Archetype Archetype => _archetype;

    /// <summary>Number of entities in this chunk (or slice).</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            AssertInitialized();
            return _rowCount >= 0 ? _rowCount : _archetype.GetChunkRowCount(_chunkIndex);
        }
    }

    /// <summary>Returns a sub-range view with the same backing storage.</summary>
    internal ChunkView Slice(int start, int length) =>
        new(_archetype, _chunkIndex, _startRow + start, length);

    [Conditional("DEBUG")]
    private void AssertInitialized()
    {
        Debug.Assert(_archetype is not null,
            "ChunkView was default-initialized; use Query.GetChunks() to obtain a valid view.");
    }

    /// <summary>Gets live entities as a span.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Entity> GetEntities()
    {
        AssertInitialized();
        var full = _archetype.GetChunkEntities(_chunkIndex);
        return _rowCount >= 0 ? full.Slice(_startRow, _rowCount) : full;
    }

    /// <summary>
    /// Gets a span of component <typeparamref name="T"/> for all rows.
    /// </summary>
    /// <remarks>
    /// The chunk's archetype must contain <typeparamref name="T"/>: Release
    /// builds do not check it and fail with an <see cref="IndexOutOfRangeException"/>
    /// when it is missing. Use <see cref="TryGetSpan{T}"/> for an optional component.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> GetSpan<T>() where T : unmanaged
    {
        AssertInitialized();
        Debug.Assert(_archetype.TryGetComponentIndex(Component<T>.ComponentType, out _),
            $"ChunkView.GetSpan<{typeof(T).Name}>() called on archetype without this component. " +
            $"The chunk's archetype types: [{string.Join(", ", _archetype.ComponentTypes)}]. " +
            $"Use ChunkView.TryGetSpan<T>() for optional components.");
        return SpanAt<T>(_archetype.GetComponentIndexFast(Component<T>.ComponentType));
    }

    /// <summary>
    /// Gets a span of component <typeparamref name="T"/> for all rows when the
    /// chunk's archetype contains <typeparamref name="T"/>; otherwise returns
    /// false and an empty span.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetSpan<T>(out Span<T> span) where T : unmanaged
    {
        AssertInitialized();
        if (!_archetype.TryGetComponentIndex(Component<T>.ComponentType, out var columnIndex))
        {
            span = default;
            return false;
        }

        span = SpanAt<T>(columnIndex);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<T> SpanAt<T>(int columnIndex) where T : unmanaged
    {
        var full = _archetype.GetChunkComponentSpan<T>(_chunkIndex, columnIndex);
        return _rowCount >= 0 ? full.Slice(_startRow, _rowCount) : full;
    }
}
