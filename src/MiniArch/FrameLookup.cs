using System.Runtime.CompilerServices;

namespace MiniArch;

/// <summary>
/// Frame-level derived index that maps a key to a contiguous span of <see cref="RowRef"/>
/// pointing into chunk storage. Build once per frame from a stable World snapshot,
/// then query any number of times.
/// </summary>
/// <remarks>
/// <para>
/// <b>Use when</b>: you need to query thousands of keys per frame (grid cells, teams, zones)
/// and/or read component values from the results. The one-time <see cref="Build{TSel}"/> cost
/// is amortized across many subsequent key lookups.
/// </para>
/// <para>
/// <b>Not for</b>: occasional single-key lookups (a few queries per frame).
/// For that, use <see cref="ComponentBucketQuery{TComponent}"/> which requires no build step.
/// </para>
/// <para>
/// <b>Lifetime</b>: Build per frame, query within the same frame's snapshot, then Clear or rebuild.
/// Indexer results are valid until the next Build or Clear.
/// </para>
/// </remarks>
public sealed class FrameLookup<TKey>
    where TKey : unmanaged, IEquatable<TKey>
{
    private const int DefaultKeyCapacity = 16;
    private const int DefaultRowCapacity = 64;

    /// <summary>Maximum representable capacity (power of two).</summary>
    internal const int MaxCapacity = 1 << 30;

    // Open-addressing key table. Its length is a power of two and at most half of it is
    // occupied (FindOrCreateSlot refuses a new key beyond that), so every probe reaches
    // an empty slot.
    private TKey[] _keys;
    private int[] _stamps;
    private int _generation;
    private int[] _keyStart;
    private int[] _keyCount;

    // CSR flat rows
    private RowRef[] _flatRows;
    private int _totalRows;
    private int _keyCountTotal;

    private int[]? _scratchCounts;

    /// <summary>
    /// Creates an empty lookup with room for the given number of distinct keys and rows.
    /// Internal storage is rounded up to a power of two.
    /// Pass the expected counts (or call <see cref="EnsureCapacity"/>) before
    /// <see cref="TryBuild{TSel}"/> if you know them in advance.
    /// </summary>
    /// <param name="initialKeyCapacity">Hint for the number of distinct keys (0 = default).</param>
    /// <param name="initialRowCapacity">Hint for the total number of rows across all keys (0 = default).</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="initialKeyCapacity"/> is negative or exceeds half of <see cref="MaxCapacity"/>,
    /// or <paramref name="initialRowCapacity"/> is negative or exceeds <see cref="MaxCapacity"/>.
    /// </exception>
    public FrameLookup(int initialKeyCapacity = 0, int initialRowCapacity = 0)
    {
        ValidateCapacity(initialKeyCapacity, MaxCapacity / 2, nameof(initialKeyCapacity));
        ValidateCapacity(initialRowCapacity, MaxCapacity, nameof(initialRowCapacity));
        var keySlots = KeySlotsFor(Math.Max(initialKeyCapacity, DefaultKeyCapacity));
        _keys = new TKey[keySlots];
        _stamps = new int[keySlots];
        _keyStart = new int[keySlots];
        _keyCount = new int[keySlots];
        _flatRows = new RowRef[CeilPow2(Math.Max(initialRowCapacity, DefaultRowCapacity))];
        _generation = 1;
    }

    /// <summary>Number of distinct keys in the current build result.</summary>
    public int KeyCount => _keyCountTotal;

    /// <summary>Total number of stored row references.</summary>
    public int RowCount => _totalRows;

    /// <summary>Resets all stored data. Internal capacity is preserved.</summary>
    public void Clear()
    {
        _generation = unchecked(_generation + 1);
        if (_generation == 0)
        {
            Array.Clear(_stamps);
            _generation = 1;
        }
        _totalRows = 0;
        _keyCountTotal = 0;
    }

    /// <summary>
    /// Ensures the lookup has room for <paramref name="minKeyCapacity"/> distinct keys
    /// and <paramref name="minRowCapacity"/> rows.
    /// Existing build results (if any) are preserved: the key-table is rehashed
    /// into the new capacity so that indexer spans remain valid.
    /// Call before <see cref="TryBuild{TSel}"/> if you know the expected counts
    /// in advance and want to avoid incremental growth during Build.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="minKeyCapacity"/> is negative or exceeds half of <see cref="MaxCapacity"/>,
    /// or <paramref name="minRowCapacity"/> is negative or exceeds <see cref="MaxCapacity"/>.
    /// </exception>
    public void EnsureCapacity(int minKeyCapacity, int minRowCapacity)
    {
        ValidateCapacity(minKeyCapacity, MaxCapacity / 2, nameof(minKeyCapacity));
        ValidateCapacity(minRowCapacity, MaxCapacity, nameof(minRowCapacity));
        Grow(KeySlotsFor(minKeyCapacity), CeilPow2(minRowCapacity));
    }

    /// <summary>
    /// Returns a zero-copy span of <see cref="RowRef"/> for the given key.
    /// Returns an empty span if the key is not present.
    /// Valid until the next <see cref="Clear"/> or <c>Build</c>.
    /// </summary>
    public ReadOnlySpan<RowRef> this[TKey key]
    {
        get
        {
            var idx = FindSlot(key);
            if (idx < 0) return default;
            return new ReadOnlySpan<RowRef>(_flatRows, _keyStart[idx], _keyCount[idx]);
        }
    }

    // ── Build ────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds the index from the world snapshot matching the query.
    /// Grows internal storage as needed: rows are sized from the matched row count
    /// before any key is hashed, and the key table doubles until the distinct keys fit.
    /// If anything throws, the lookup is cleared and the exception is rethrown.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="world"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The data exceeds <see cref="MaxCapacity"/> and cannot be represented.</exception>
    public void Build<TSel>(World world, QueryDescription query, TSel selector = default)
        where TSel : struct, IFrameKeySelector<TKey>
    {
        ArgumentNullException.ThrowIfNull(world);

        try
        {
            var chunks = world.Query(in query).GetChunks();
            var rows = CountRows(chunks);
            if (rows > MaxCapacity)
                ThrowBuildFailed();
            Grow(_keys.Length, CeilPow2(rows));

            while (!TryBuildCore(chunks, selector))
            {
                if (_keys.Length >= MaxCapacity)
                    ThrowBuildFailed();
                Grow(_keys.Length * 2, 0);
            }
        }
        catch
        {
            Clear();
            throw;
        }
    }

    /// <summary>
    /// Tries to build using the current internal capacity.
    /// Returns false if capacity is exceeded — lookup is cleared on failure.
    /// If the caller-supplied <paramref name="selector"/>,
    /// <c>TKey.GetHashCode()</c>, or <c>IEquatable&lt;TKey&gt;.Equals()</c>
    /// throws, the lookup is cleared and the exception is rethrown so that
    /// partial state is never exposed.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="world"/> is null.</exception>
    public bool TryBuild<TSel>(World world, QueryDescription query, TSel selector = default)
        where TSel : struct, IFrameKeySelector<TKey>
    {
        ArgumentNullException.ThrowIfNull(world);

        try
        {
            return TryBuildCore(world.Query(in query).GetChunks(), selector);
        }
        catch
        {
            Clear();
            throw;
        }
    }

    private bool TryBuildCore<TSel>(ReadOnlySpan<ChunkView> chunks, TSel selector)
        where TSel : struct, IFrameKeySelector<TKey>
    {
        Clear();
        if (CountRows(chunks) > _flatRows.Length)
            return false;

        var tempCounts = GetScratchCounts();
        var distinctKeys = 0;

        // Copy selector for each pass so that a mutable-struct selector
        // (one whose Select mutates its own fields) produces the same
        // sequence in both passes.
        var countSelector = selector;
        var scatterSelector = selector;

        // Pass 1: count per key
        for (var ci = 0; ci < chunks.Length; ci++)
        {
            var entities = chunks[ci].GetEntities();
            for (var ri = 0; ri < entities.Length; ri++)
            {
                var key = countSelector.Select(entities[ri], chunks, ci, ri);
                var slot = FindOrCreateSlot(key, ref distinctKeys);
                if (slot < 0) { Clear(); return false; }
                tempCounts[slot]++;
            }
        }

        // Prefix sum
        var cursor = 0;
        for (var i = 0; i < _keys.Length; i++)
        {
            if (_stamps[i] != _generation) continue;
            _keyStart[i] = cursor;
            _keyCount[i] = tempCounts[i];
            cursor += tempCounts[i];
        }

        // Pass 2: stable scatter
        for (var ci = 0; ci < chunks.Length; ci++)
        {
            var entities = chunks[ci].GetEntities();
            for (var ri = 0; ri < entities.Length; ri++)
            {
                var key = scatterSelector.Select(entities[ri], chunks, ci, ri);
                var slot = FindSlot(key);
                if (slot < 0 || tempCounts[slot] <= 0)
                    ThrowUnstableSelector();
                var pos = _keyStart[slot] + _keyCount[slot] - tempCounts[slot];
                tempCounts[slot]--;
                _flatRows[pos] = new RowRef(ci, ri);
            }
        }

        _totalRows = cursor;
        _keyCountTotal = distinctKeys;
        return true;
    }

    // ── Private helpers ───────────────────────────────────────────────────

    private static int CountRows(ReadOnlySpan<ChunkView> chunks)
    {
        var rows = 0;
        foreach (var chunk in chunks)
            rows += chunk.Count;
        return rows;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindSlot(TKey key)
    {
        var mask = (uint)(_keys.Length - 1);
        var idx = (uint)key.GetHashCode() & mask;
        while (true)
        {
            if (_stamps[idx] != _generation) return -1;
            if (EqualityComparer<TKey>.Default.Equals(_keys[idx], key)) return (int)idx;
            idx = (idx + 1) & mask;
        }
    }

    /// <summary>
    /// Finds the slot for <paramref name="key"/>, creating it if absent.
    /// Probes the existing entries first so that a key already in the table
    /// is always accepted; a new key is refused (-1) once half the table is occupied.
    /// </summary>
    private int FindOrCreateSlot(TKey key, ref int distinctKeys)
    {
        var mask = (uint)(_keys.Length - 1);
        var idx = (uint)key.GetHashCode() & mask;
        while (true)
        {
            if (_stamps[idx] != _generation)
            {
                if (distinctKeys >= _keys.Length >> 1)
                    return -1;
                _stamps[idx] = _generation;
                _keys[idx] = key;
                distinctKeys++;
                return (int)idx;
            }
            if (EqualityComparer<TKey>.Default.Equals(_keys[idx], key))
                return (int)idx;
            idx = (idx + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int[] GetScratchCounts()
    {
        var keySlots = _keys.Length;
        if (_scratchCounts == null || _scratchCounts.Length < keySlots)
        {
            _scratchCounts = new int[keySlots];
        }
        else
        {
            Array.Clear(_scratchCounts, 0, keySlots);
        }
        return _scratchCounts;
    }

    /// <summary>
    /// Grows the key table to at least <paramref name="keySlots"/> slots and the row
    /// array to at least <paramref name="rowCapacity"/> rows, preserving the current result.
    /// </summary>
    private void Grow(int keySlots, int rowCapacity)
    {
        var newKeys = _keys;
        var newStamps = _stamps;
        var newStarts = _keyStart;
        var newCounts = _keyCount;

        if (keySlots > _keys.Length)
        {
            newKeys = new TKey[keySlots];
            newStamps = new int[keySlots];
            newStarts = new int[keySlots];
            newCounts = new int[keySlots];
            Rehash(newKeys, newStamps, newStarts, newCounts);
        }

        var newRows = _flatRows;
        if (rowCapacity > _flatRows.Length)
        {
            newRows = new RowRef[rowCapacity];
            Array.Copy(_flatRows, newRows, _totalRows);
        }

        // Publish only after every allocation and rehash has succeeded.
        _keys = newKeys;
        _stamps = newStamps;
        _keyStart = newStarts;
        _keyCount = newCounts;
        _flatRows = newRows;
    }

    private void Rehash(TKey[] newKeys, int[] newStamps, int[] newStarts, int[] newCounts)
    {
        var mask = (uint)(newKeys.Length - 1);
        for (var i = 0; i < _keys.Length; i++)
        {
            if (_stamps[i] != _generation)
                continue;

            var key = _keys[i];
            var index = (uint)key.GetHashCode() & mask;
            while (newStamps[index] == _generation)
                index = (index + 1) & mask;

            newStamps[index] = _generation;
            newKeys[index] = key;
            newStarts[index] = _keyStart[i];
            newCounts[index] = _keyCount[i];
        }
    }

    /// <summary>Key-table length that holds <paramref name="keys"/> distinct keys at load 1/2.</summary>
    private static int KeySlotsFor(int keys) => CeilPow2(2 * keys);

    private static void ThrowBuildFailed() =>
        throw new InvalidOperationException(
            $"FrameLookup<{typeof(TKey).Name}>.Build failed: the matched rows or distinct keys exceed " +
            $"the representable limit ({MaxCapacity} rows, {MaxCapacity / 2} keys).");

    private static void ThrowUnstableSelector() =>
        throw new InvalidOperationException(
            $"FrameLookup<{typeof(TKey).Name}>.TryBuild requires the selector to return " +
            "the same key for each row in both build passes.");

    private static void ValidateCapacity(int capacity, int max, string paramName)
    {
        if ((uint)capacity > (uint)max)
        {
            throw new ArgumentOutOfRangeException(
                paramName, capacity, $"Capacity must be between 0 and {max}.");
        }
    }

    private static int CeilPow2(int n)
    {
        if (n <= 0) return 1;
        n--;
        n |= n >> 1;
        n |= n >> 2;
        n |= n >> 4;
        n |= n >> 8;
        n |= n >> 16;
        return n + 1;
    }
}
