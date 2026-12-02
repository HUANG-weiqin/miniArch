using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniArch.Core;

[SkipLocalsInit]
internal sealed partial class Archetype
{
    // ──────────────────────────────────────────────
    //  Row mapping
    // ──────────────────────────────────────────────

    // Global row r lives in chunk r >> shift at local row r & mask. Flat storage
    // never holds more than one segment of rows, so every flat row maps to
    // (0, r): the mapping holds in both modes.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (int Chunk, int LocalRow) GetChunkAndLocal(int globalRow) => (globalRow >> _segmentBitShift, globalRow & _segmentMask);

    /// <summary>
    /// Returns a managed reference to one component cell of a flat or chunked
    /// archetype. Used by the typed accessors and the raw byte accessors.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetColumnRef(Archetype arch, int columnIndex, int row, int elementSize)
    {
        if (!arch.IsChunked)
        {
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arch._data),
                arch._columnByteOffsets[columnIndex] + row * elementSize);
        }
        var (chunk, localRow) = arch.GetChunkAndLocal(row);
        Debug.Assert((uint)chunk < (uint)arch._segmentCount,
            $"GetColumnRef: chunk={chunk} >= _segmentCount={arch._segmentCount}. " +
            $"row={row} should guarantee chunk < _segmentCount.");
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arch._segments[chunk].Data),
            arch._columnByteOffsets[columnIndex] + localRow * elementSize);
    }

    // ──────────────────────────────────────────────
    //  Chunks: flat storage is chunk 0, chunked storage has one chunk per segment
    // ──────────────────────────────────────────────

    /// <summary>
    /// Number of chunks: one per segment of a chunked archetype, one for flat storage.
    /// </summary>
    internal int ChunkCount => IsChunked ? _segmentCount : 1;

    /// <summary>
    /// The entity and data arrays of <paramref name="chunk"/>: a segment, or the
    /// flat arrays as chunk 0. Columns sit at <c>_columnByteOffsets</c>, and only
    /// the first <see cref="GetChunkRowCount"/> rows are live.
    /// </summary>
    internal Segment GetChunk(int chunk) =>
        IsChunked ? _segments[chunk] : new Segment { Entities = _entities, Data = _data };

    /// <summary>
    /// Live rows in one chunk, derived from <see cref="EntityCount"/>: rows fill
    /// chunks front to back, so only the chunk holding the last row can be
    /// partial and later chunks are empty. Flat storage never holds more than one
    /// segment of rows, so the same formula covers it as chunk 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetChunkRowCount(int chunk) =>
        (int)Math.Clamp(_count - ((long)chunk << _segmentBitShift), 0, _segmentCapacity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<Entity> GetChunkEntities(int chunk) =>
        IsChunked
            ? _segments[chunk].Entities.AsSpan(0, GetChunkRowCount(chunk))
            : _entities.AsSpan(0, _count);

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<T> GetChunkComponentSpan<T>(int chunk, int columnIndex) where T : unmanaged
    {
        if (!IsChunked)
            return MemoryMarshal.CreateSpan(ref GetFlatComponentRef<T>(columnIndex), _count);

        ref var data = ref MemoryMarshal.GetArrayDataReference(_segments[chunk].Data);
        return MemoryMarshal.CreateSpan(
            ref Unsafe.As<byte, T>(ref Unsafe.Add(ref data, _columnByteOffsets[columnIndex])),
            GetChunkRowCount(chunk));
    }

    internal int SegmentCapacity => _segmentCapacity;

    // ──────────────────────────────────────────────
    //  Growth and promotion
    // ──────────────────────────────────────────────

    internal void EnsureCapacity(int requiredCapacity)
    {
        if (requiredCapacity <= Capacity) return;

        if (!IsChunked)
        {
            // Flat storage doubles up to one segment; a larger target promotes.
            // _capacity <= _segmentCapacity <= 2^21, so the doubling cannot overflow.
            var newCapacity = Math.Max(requiredCapacity, _capacity * 2);
            if (newCapacity <= _segmentCapacity)
            {
                GrowFlat(newCapacity);
                return;
            }

            PromoteToChunked();
        }

        GrowChunked(requiredCapacity - Capacity);
    }

    private void GrowFlat(int newCapacity)
    {
        var newOffsets = new int[_elementSizes.Length];
        var grown = new Segment
        {
            Entities = new Entity[newCapacity],
            Data = GC.AllocateArray<byte>(ComputeColumnLayout(_elementSizes, newCapacity, newOffsets))
        };
        CopyRows(GetChunk(0), _columnByteOffsets, 0, grown, newOffsets, 0, _count);

        _entities = grown.Entities;
        _data = grown.Data;
        _columnByteOffsets = newOffsets;
        _capacity = newCapacity;
    }

    // Promotes flat storage to chunked storage without copying a row: flat
    // storage first grows to exactly one segment, whose layout is the segment
    // layout, and then becomes segment 0.
    private void PromoteToChunked()
    {
        if (_capacity < _segmentCapacity)
            GrowFlat(_segmentCapacity);

        _segments = [new Segment { Entities = _entities, Data = _data }];
        _segmentCount = 1;
        _entities = null!;
        _data = null!;
        AssertSegmentInvariants();
    }

    // Appends segments until `need` more rows fit. Existing segments are not touched.
    private void GrowChunked(int need)
    {
        // Columns sit back to back, so a segment's bytes end where its last column ends.
        var segBytes = _elementSizes.Length == 0
            ? 0
            : _columnByteOffsets[^1] + _elementSizes[^1] * _segmentCapacity;
        while (need > 0)
        {
            var seg = new Segment
            {
                Entities = new Entity[_segmentCapacity],
                Data = GC.AllocateArray<byte>(segBytes)
            };
            var newIdx = _segmentCount;
            if (_segments.Length == newIdx)
                Array.Resize(ref _segments, Math.Max(newIdx * 2, 4));
            _segments[newIdx] = seg;
            _segmentCount++;
            need -= _segmentCapacity;
        }
    }

    // Live rows occupy global rows [0, _count) and global row r lives in
    // segment r >> _segmentBitShift, so segment i holds
    // clamp(_count - i * _segmentCapacity, 0, _segmentCapacity) rows. Nothing
    // else is stored per segment; the only invariant left to check is that
    // every segment has the shared capacity and that they cover _count.
    [Conditional("DEBUG")]
    private void AssertSegmentInvariants()
    {
        if (!IsChunked) return;
        for (var i = 0; i < _segmentCount; i++)
        {
            Debug.Assert(_segments[i].Entities.Length == _segmentCapacity,
                $"Segment {i} entity capacity ({_segments[i].Entities.Length}) != _segmentCapacity ({_segmentCapacity}).");
        }
        Debug.Assert((long)_segmentCount * _segmentCapacity >= _count,
            $"{_segmentCount} segments of {_segmentCapacity} rows cannot hold {_count} rows.");
    }

    // ──────────────────────────────────────────────
    //  Row allocation and removal
    // ──────────────────────────────────────────────

    internal int AddEntity(Entity entity)
    {
        var row = AllocateRows(1);
        WriteEntityAt(row, entity);
        return row;
    }

    internal int AllocateRows(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count == 0)
            return _count;

        EnsureCapacity(_count + count);

        // New rows always continue the global row space.
        var row = _count;
        _count += count;
        AssertSegmentInvariants();
        return row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteEntityAt(int globalRow, Entity entity)
    {
        if (!IsChunked)
        {
            _entities[globalRow] = entity;
            return;
        }
        var (chunk, localRow) = GetChunkAndLocal(globalRow);
        _segments[chunk].Entities[localRow] = entity;
    }

    private void AssertValidRow(int row)
    {
        if ((uint)row >= (uint)_count)
            throw new ArgumentOutOfRangeException(nameof(row));
    }

    /// <summary>
    /// Swap-removes <paramref name="row"/>: the last row moves into it and the
    /// moved entity's record in <paramref name="records"/> follows. The moved
    /// entity stays in this archetype, so only its <c>RowIndex</c> changes.
    /// With <paramref name="moveData"/> false only the entity column moves; the
    /// caller copies the moved row's component bytes itself (see
    /// <see cref="World.DestroyEachIfAlive"/>).
    /// </summary>
    /// <returns>The entity moved into <paramref name="row"/>, or <c>default</c>
    /// when <paramref name="row"/> was the last row.</returns>
    internal Entity RemoveAt(int row, EntityRecord[] records, bool moveData = true)
    {
        AssertValidRow(row);
        var last = _count - 1;
        Entity moved = default;
        if (!IsChunked)
        {
            if (row != last)
            {
                moved = _entities[last];
                _entities[row] = moved;
                if (moveData)
                    CopyRowData(_data, last, _data, row);
                records[moved.Id].RowIndex = row;
            }
            _entities[last] = default;
        }
        else
        {
            // The last row may sit in another segment: a cross-segment move.
            var (lastChunk, lastLocalRow) = GetChunkAndLocal(last);
            ref var lastSegment = ref _segments[lastChunk];
            if (row != last)
            {
                var (chunk, localRow) = GetChunkAndLocal(row);
                ref var segment = ref _segments[chunk];
                moved = lastSegment.Entities[lastLocalRow];
                segment.Entities[localRow] = moved;
                if (moveData)
                    CopyRowData(lastSegment.Data, lastLocalRow, segment.Data, localRow);
                records[moved.Id].RowIndex = row;
            }
            lastSegment.Entities[lastLocalRow] = default;
        }

        _count--;
        AssertSegmentInvariants();
        return moved;
    }

    internal void CompactRemoveRows(ReadOnlySpan<int> rowsToRemove, int[] rowMarks, int markGen, EntityRecord[] records)
    {
        if (rowsToRemove.Length == 0)
        {
            return;
        }

        if (rowsToRemove.Length == _count)
        {
            ResetCount();
            return;
        }

        // Caller (CompactPartiallyDestroyedArchetypes) already routes sparse
        // groups to per-entity RemoveAt. This path is only reached for dense
        // groups (R ≥ M/5), where a single-pass hole-fill scan is optimal.
        for (var i = 0; i < rowsToRemove.Length; i++)
        {
            rowMarks[rowsToRemove[i]] = markGen;
        }

        var oldCount = _count;
        var newCount = oldCount - rowsToRemove.Length;
        var tail = oldCount - 1;

        for (var row = 0; row < newCount; row++)
        {
            if (rowMarks[row] != markGen)
            {
                continue;
            }

            while (rowMarks[tail] == markGen)
            {
                tail--;
            }

            var entity = GetEntity(tail);
            WriteEntityAt(row, entity);
            CopyRow(tail, row);
            records[entity.Id].RowIndex = row; // survivor stays in this archetype
            tail--;
        }

        // Clear the dead entity slots chunk by chunk.
        for (var row = newCount; row < oldCount;)
        {
            var (chunk, localRow) = GetChunkAndLocal(row);
            var rows = Math.Min(oldCount - row, _segmentCapacity - localRow);
            Array.Clear(GetChunk(chunk).Entities, localRow, rows);
            row += rows;
        }

        _count = newCount;
        AssertSegmentInvariants();
    }

    internal void ResetCount()
    {
        _count = 0;
    }

    // ──────────────────────────────────────────────
    //  Entity and component access
    // ──────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity GetEntity(int row)
    {
        if (!IsChunked)
            return _entities[row];

        var (chunk, localRow) = GetChunkAndLocal(row);
        return _segments[chunk].Entities[localRow];
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetFlatComponentRef<T>(int columnIndex) where T : unmanaged
    {
        Debug.Assert(!IsChunked, "GetFlatComponentRef requires non-chunked archetype.");
        return ref Unsafe.As<byte, T>(ref Unsafe.Add(
            ref MemoryMarshal.GetArrayDataReference(_data),
            _columnByteOffsets[columnIndex]));
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetComponentRefAt<T>(int columnIndex, int row) where T : unmanaged =>
        ref Unsafe.As<byte, T>(ref GetColumnRef(this, columnIndex, row, Unsafe.SizeOf<T>()));

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetComponentAtTyped<T>(int columnIndex, int row, in T value) where T : unmanaged
    {
        ref var target = ref GetComponentRefAt<T>(columnIndex, row);
        target = value;
    }

    /// <summary>
    /// Returns the byte offset of the component column at the given column index.
    /// Used by callers that cache the offset outside a hot loop to avoid
    /// per-iteration array lookups.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetColumnByteOffset(int columnIndex) => _columnByteOffsets[columnIndex];

    /// <summary>
    /// Flat-storage write at a caller-cached column byte offset
    /// (<see cref="GetColumnByteOffset"/>). Flat archetypes only.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetComponentAtFlat<T>(int byteOffset, int row, in T value) where T : unmanaged
    {
        Debug.Assert(!IsChunked, "SetComponentAtFlat requires non-chunked archetype.");
        Unsafe.As<byte, T>(ref Unsafe.Add(
            ref MemoryMarshal.GetArrayDataReference(_data),
            byteOffset + row * Unsafe.SizeOf<T>())) = value;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T GetComponentAt<T>(int columnIndex, int row) where T : unmanaged
    {
        return GetComponentRefAt<T>(columnIndex, row);
    }

    // Flat archetypes only; a test and benchmark helper.
    internal Span<T> GetFlatComponentSpan<T>(ComponentType component) where T : unmanaged
    {
        Debug.Assert(!IsChunked, "GetFlatComponentSpan requires non-chunked archetype.");
        return GetChunkComponentSpan<T>(0, GetComponentIndex(component));
    }

    internal unsafe void ReadComponentRaw(int columnIndex, int row, byte* destination)
    {
        var size = _elementSizes[columnIndex];
        Unsafe.CopyBlockUnaligned(ref *destination, ref GetColumnRef(this, columnIndex, row, size), (uint)size);
    }

    /// <summary>
    /// Base of one column of a flat (non-chunked) archetype; row r of the column
    /// is at <c>base + r * elementSize</c>. The reference is valid only until the
    /// archetype's storage is next reallocated (a row is added or the archetype
    /// is promoted), so callers must drop it before any such operation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref byte GetFlatColumnBase(int columnIndex)
    {
        Debug.Assert(!IsChunked, "GetFlatColumnBase requires a flat archetype.");
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_data), _columnByteOffsets[columnIndex]);
    }

    internal unsafe void WriteComponentRaw(int columnIndex, int row, byte* source)
    {
        var size = _elementSizes[columnIndex];
        CopySmall(ref GetColumnRef(this, columnIndex, row, size), ref *source, size);
    }

    /// <summary>
    /// Returns a read-only span over the raw bytes of a single component cell.
    /// Zero-allocation; the span points directly into the archetype's backing store.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetComponentBytes(int columnIndex, int row) =>
        GetWritableComponentBytes(columnIndex, row);

    /// <summary>
    /// Writable span over one component cell. <paramref name="row"/> must be a
    /// live row: the span is built from a raw reference, not a bounds-checked slice.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> GetWritableComponentBytes(int columnIndex, int row)
    {
        var size = _elementSizes[columnIndex];
        return MemoryMarshal.CreateSpan(ref GetColumnRef(this, columnIndex, row, size), size);
    }

    // ──────────────────────────────────────────────
    //  Row copies
    // ──────────────────────────────────────────────

    /// <summary>
    /// Copies row <paramref name="sourceRow"/> of <paramref name="source"/> into row
    /// <paramref name="destinationRow"/> of this archetype when the two signatures
    /// differ by exactly one component. Columns follow the sorted signature, so
    /// every other column keeps its order: <paramref name="extraColumn"/> is the
    /// column only the larger archetype has, in this archetype for an Add
    /// (<paramref name="extraInDestination"/>) and in the source for a Remove.
    /// The caller already looked that column up, so no column is searched here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CopyRowAcrossEdge(
        Archetype source, int sourceRow, int destinationRow, int extraColumn, bool extraInDestination)
    {
        Debug.Assert(
            extraInDestination
                ? _elementSizes.Length == source._elementSizes.Length + 1
                : _elementSizes.Length + 1 == source._elementSizes.Length,
            "CopyRowAcrossEdge needs signatures that differ by one component.");

        // Columns before the extra one line up; after it, the source column is
        // one lower for an Add and one higher for a Remove. Each row's chunk is
        // resolved once. Copies stay in managed-ref space: chunk arrays are not
        // pinned, so a raw pointer would dangle across a compacting GC.
        ref var destinationData = ref GetRowChunkData(destinationRow, out var destinationLocalRow);
        ref var sourceData = ref source.GetRowChunkData(sourceRow, out var sourceLocalRow);
        var destinationOffsets = _columnByteOffsets;
        var sourceOffsets = source._columnByteOffsets;
        var shift = extraInDestination ? -1 : 1;
        var sizes = _elementSizes;
        for (var column = 0; column < sizes.Length; column++)
        {
            if (column == extraColumn && extraInDestination)
                continue;
            var size = sizes[column];
            var sourceColumn = column < extraColumn ? column : column + shift;
            CopySmall(
                ref Unsafe.Add(ref destinationData, destinationOffsets[column] + destinationLocalRow * size),
                ref Unsafe.Add(ref sourceData, sourceOffsets[sourceColumn] + sourceLocalRow * size),
                size);
        }
    }

    // Start of the data array of the chunk holding `row`, and the row's index
    // in that chunk. Valid until the archetype's storage is next reallocated.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte GetRowChunkData(int row, out int localRow)
    {
        var (chunk, local) = GetChunkAndLocal(row);
        localRow = local;
        return ref MemoryMarshal.GetArrayDataReference(IsChunked ? _segments[chunk].Data : _data);
    }

    /// <summary>
    /// Copies every component of row <paramref name="source"/> over row
    /// <paramref name="destination"/> of this archetype. The entity column is
    /// not touched.
    /// </summary>
    internal void CopyRow(int source, int destination)
    {
        var (sourceChunk, sourceLocalRow) = GetChunkAndLocal(source);
        var (destinationChunk, destinationLocalRow) = GetChunkAndLocal(destination);
        CopyRowData(GetChunk(sourceChunk).Data, sourceLocalRow, GetChunk(destinationChunk).Data, destinationLocalRow);
    }

    // Copies one row of every column between two chunk data arrays of this
    // archetype; both use _columnByteOffsets.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CopyRowData(byte[] source, int sourceLocalRow, byte[] destination, int destinationLocalRow)
    {
        ref var srcRef = ref MemoryMarshal.GetArrayDataReference(source);
        ref var dstRef = ref MemoryMarshal.GetArrayDataReference(destination);
        var offsets = _columnByteOffsets;
        var sizes = _elementSizes;
        for (var col = 0; col < sizes.Length; col++)
        {
            var off = offsets[col];
            var size = sizes[col];
            CopySmall(
                ref Unsafe.Add(ref dstRef, off + destinationLocalRow * size),
                ref Unsafe.Add(ref srcRef, off + sourceLocalRow * size),
                size);
        }
    }

    // Copies `rows` rows, entities and every column, from row `sourceRow` of a
    // block laid out by `sourceOffsets` to row `destinationRow` of a block laid
    // out by `destinationOffsets`. A block is a chunk or a packed backup.
    private void CopyRows(Segment source, ReadOnlySpan<int> sourceOffsets, int sourceRow,
        Segment destination, ReadOnlySpan<int> destinationOffsets, int destinationRow, int rows)
    {
        Array.Copy(source.Entities, sourceRow, destination.Entities, destinationRow, rows);
        ref var srcRef = ref MemoryMarshal.GetArrayDataReference(source.Data);
        ref var dstRef = ref MemoryMarshal.GetArrayDataReference(destination.Data);
        for (var col = 0; col < _elementSizes.Length; col++)
        {
            var size = _elementSizes[col];
            Unsafe.CopyBlockUnaligned(
                ref Unsafe.Add(ref dstRef, destinationOffsets[col] + destinationRow * size),
                ref Unsafe.Add(ref srcRef, sourceOffsets[col] + sourceRow * size),
                checked((uint)(rows * size)));
        }
    }

    /// <summary>
    /// Appends every live row of <paramref name="source"/>, an archetype with
    /// the same signature, to this empty archetype: entities and component
    /// values, in row order.
    /// </summary>
    internal void CopyRowsFrom(Archetype source)
    {
        if (!_signature.Equals(source._signature))
            throw new ArgumentException("Source archetype signature must match.", nameof(source));
        if (_count != 0)
            throw new InvalidOperationException("The destination archetype must be empty.");

        AllocateRows(source._count);

        // Same signature, same segment capacity: row r is in chunk r >> shift
        // on both sides, so the chunks line up one to one.
        for (var chunk = 0; chunk < ChunkCount; chunk++)
        {
            var rows = GetChunkRowCount(chunk);
            if (rows == 0)
                break;
            CopyRows(source.GetChunk(chunk), source._columnByteOffsets, 0, GetChunk(chunk), _columnByteOffsets, 0, rows);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopySmall(ref byte destination, ref byte source, int size)
    {
        switch (size)
        {
            case 1:
                destination = source;
                return;
            case 2:
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<short>(ref source));
                return;
            case 4:
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<int>(ref source));
                return;
            case 8:
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref source));
                return;
            case 12:
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref source));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8),
                    Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref source, 8)));
                return;
            case 16:
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref source));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8),
                    Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref source, 8)));
                return;
            default:
                Unsafe.CopyBlockUnaligned(ref destination, ref source, (uint)size);
                return;
        }
    }

    // ──────────────────────────────────────────────
    //  Packed backup (rollback)
    // ──────────────────────────────────────────────

    /// <summary>
    /// Fills <paramref name="offsets"/> with the layout of a packed backup of
    /// <paramref name="count"/> rows, which is the column layout of a
    /// <paramref name="count"/>-row chunk, and returns its byte size.
    /// <see cref="CopyToPackedBackup"/> writes this layout and
    /// <see cref="RestorePackedBackup"/> reads it.
    /// </summary>
    internal int ComputePackedBackupLayout(int count, Span<int> offsets) =>
        ComputeColumnLayout(_elementSizes, count, offsets);

    /// <summary>
    /// Copies the live rows into a packed backup laid out by
    /// <see cref="ComputePackedBackupLayout"/> for <see cref="EntityCount"/> rows.
    /// Dead rows past the count are skipped, so the cost follows live rows,
    /// not capacity.
    /// </summary>
    internal void CopyToPackedBackup(Entity[] entities, byte[] data, ReadOnlySpan<int> offsets)
    {
        var backup = new Segment { Entities = entities, Data = data };
        for (var chunk = 0; chunk < ChunkCount; chunk++)
        {
            var rows = GetChunkRowCount(chunk);
            if (rows == 0)
                break;
            CopyRows(GetChunk(chunk), _columnByteOffsets, 0, backup, offsets, chunk << _segmentBitShift, rows);
        }
    }

    /// <summary>
    /// Replaces the rows with <paramref name="count"/> rows from a packed backup
    /// written by <see cref="CopyToPackedBackup"/>. The current storage layout
    /// is used, so a backup captured before a promotion restores into the
    /// promoted archetype.
    /// </summary>
    internal void RestorePackedBackup(Entity[] entities, byte[] data, ReadOnlySpan<int> offsets, int count)
    {
        EnsureCapacity(count);
        _count = count;

        var backup = new Segment { Entities = entities, Data = data };
        for (var chunk = 0; chunk < ChunkCount; chunk++)
        {
            var rows = GetChunkRowCount(chunk);
            if (rows == 0)
                break;
            CopyRows(backup, offsets, chunk << _segmentBitShift, GetChunk(chunk), _columnByteOffsets, 0, rows);
        }
        AssertSegmentInvariants();
    }

    // ──────────────────────────────────────────────
    //  Layout and component validation
    // ──────────────────────────────────────────────

    // Validates every component type once, at archetype creation, and returns
    // the per-row byte size of each column.
    private static int[] ComputeElementSizes(Type[] componentTypes)
    {
        if (componentTypes.Length == 0)
            return Array.Empty<int>();

        var elementSizes = new int[componentTypes.Length];
        for (var index = 0; index < componentTypes.Length; index++)
        {
            ThrowIfManagedComponent(componentTypes[index]);
            var elementSize = ComponentSizeCache.GetSize(componentTypes[index]);
            AssertPositiveElementSize(elementSize, componentTypes[index]);
            elementSizes[index] = elementSize;
        }

        return elementSizes;
    }

    // The column layout of a block of `rows` rows: fills `offsets` and returns
    // the block's byte size. Columns sit back to back, each aligned to
    // min(element size, 8). Every chunk is laid out this way (flat storage for
    // its capacity, a segment for the segment capacity), and so is a packed
    // backup for its row count.
    private static int ComputeColumnLayout(int[] elementSizes, int rows, Span<int> offsets)
    {
        checked
        {
            var totalBytes = 0;
            for (var index = 0; index < elementSizes.Length; index++)
            {
                var elementSize = elementSizes[index];
                totalBytes = AlignUp(totalBytes, Math.Min(elementSize, 8));
                offsets[index] = totalBytes;
                totalBytes += elementSize * rows;
            }
            return totalBytes;
        }
    }

    private static void ThrowIfManagedComponent(Type type)
    {
        if (ComponentLayout.IsManaged(type))
        {
            throw new NotSupportedException(
                $"Component {ComponentSchemaCodec.GetDisplayName(type)} contains managed references " +
                "and cannot be stored in flat byte chunks.");
        }

        // LayoutKind.Auto lets the CLR reorder fields for optimal alignment.
        // Archetype and command/delta paths store and copy native component
        // cells, so host-specific field positions could assign different
        // logical values after a raw cell transfer. An Auto field nested in a
        // Sequential struct (DateTime, DateTimeOffset, ValueTuple, a user Auto
        // struct) carries its host-specific layout too, so the whole field
        // graph must be free of Auto layout.
        if (ComponentLayout.FindAutoLayout(type) is { } autoType)
        {
            var location = autoType == type
                ? ""
                : $" through field type {ComponentSchemaCodec.GetDisplayName(autoType)}";
            throw new NotSupportedException(
                $"Component {ComponentSchemaCodec.GetDisplayName(type)} uses LayoutKind.Auto{location}, " +
                "which allows the CLR to reorder fields. This breaks cross-host " +
                "determinism because different hosts may produce different byte " +
                "layouts. Apply [StructLayout(LayoutKind.Sequential)] to the type " +
                "or replace the field.");
        }
    }

    private static void AssertPositiveElementSize(int elementSize, Type componentType)
    {
        if (elementSize <= 0)
            throw new InvalidOperationException($"Component '{componentType.Name}' has non-positive size {elementSize}.");
    }

    private static int AlignUp(int value, int alignment)
    {
        if (alignment <= 1) return value;
        var remainder = value % alignment;
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }
}
