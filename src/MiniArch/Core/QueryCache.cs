using System.Runtime.CompilerServices;

namespace MiniArch.Core;

using MiniArch;

/// <summary>
/// Cached archetype query with ordered world snapshot invalidation.
/// Archetypes are never removed; the world's _archetypeSnapshot is ordered
/// by stable component type identity sets. Matched archetypes are rebuilt
/// from scratch on any count change (cold path).
/// </summary>
internal sealed class QueryCache
{
    private readonly World _world;
    private readonly QueryFilter _filter;
    private readonly object _refreshLock = new();
    private int _refreshCount;

    // Pre-computed filter masks (immutable after construction).
    private readonly ComponentMask _requiredMask;
    private readonly ComponentMask _excludedMask;
    private readonly ComponentMask _anyMask;

    // Unique matched archetypes (no duplicates, for entity enumeration).
    private Archetype[] _snapshotArchetypes = [];
    private int _matchedArchetypeCount;

    // One ChunkView per chunk of each matched archetype (for chunk iteration).
    private ChunkView[] _snapshotChunkViews = [];
    private int _chunkViewCount;

    private int _lastArchetypeCount = -1;

    // Chunk count of each matched archetype when its views were built (indexed
    // parallel to _snapshotArchetypes). A view addresses its archetype by chunk
    // index, so views stay valid while the count is unchanged, including
    // across a promotion: flat storage is chunk 0 and becomes segment 0.
    private int[] _archetypeChunkCounts = [];

    internal QueryCache(World world, QueryFilter filter)
    {
        _world = world;
        _filter = filter;
        _requiredMask = ComputeFilterMask(filter.Required.AsSpan());
        _excludedMask = ComputeFilterMask(filter.Excluded.AsSpan());
        _anyMask = ComputeFilterMask(filter.Any.AsSpan());
    }

    internal QueryFilter Filter => _filter;

    internal int RefreshCount => Volatile.Read(ref _refreshCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<Archetype> GetArchetypeSpan()
    {
        EnsureRefreshed();
        return _snapshotArchetypes.AsSpan(0, _matchedArchetypeCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Archetype[] GetArchetypeArray(out int count)
    {
        EnsureRefreshed();
        count = _matchedArchetypeCount;
        return _snapshotArchetypes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<ChunkView> GetChunkViewSpan()
    {
        EnsureRefreshed();
        return _snapshotChunkViews.AsSpan(0, _chunkViewCount);
    }

    // Every accessor goes through here, so the Debug structural-change check
    // covers them all.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureRefreshed()
    {
        _world.AssertNoStructChange();
        var currentCount = _world.ArchetypeCount;
        if (currentCount != Volatile.Read(ref _lastArchetypeCount))
        {
            Refresh();
            return;
        }

        // A matched archetype that gained segments needs views for them.
        for (var i = 0; i < _matchedArchetypeCount; i++)
        {
            if (_snapshotArchetypes[i].ChunkCount != Volatile.Read(ref _archetypeChunkCounts[i]))
            {
                RefreshViewsOnly();
                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Refresh()
    {
        lock (_refreshLock)
        {
            // Double-check: another thread may have refreshed while we waited.
            if (_world.ArchetypeCount == Volatile.Read(ref _lastArchetypeCount))
                return;
            RebuildCache();
            Interlocked.Increment(ref _refreshCount);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefreshViewsOnly()
    {
        lock (_refreshLock)
        {
            RebuildChunkViews();
            Interlocked.Increment(ref _refreshCount);
        }
    }

    /// <summary>
    /// Rebuilds the chunk views of the matched archetypes: one view per chunk.
    /// Runs after a rematch, and alone when a matched archetype gained segments.
    /// </summary>
    private void RebuildChunkViews()
    {
        var totalViews = 0;
        for (var i = 0; i < _matchedArchetypeCount; i++)
            totalViews += _snapshotArchetypes[i].ChunkCount;

        if (_snapshotChunkViews.Length < totalViews)
        {
            var newLen = Math.Max(totalViews, _snapshotChunkViews.Length == 0 ? 4 : _snapshotChunkViews.Length * 2);
            Array.Resize(ref _snapshotChunkViews, newLen);
        }

        var ci = 0;
        for (var i = 0; i < _matchedArchetypeCount; i++)
        {
            var a = _snapshotArchetypes[i];
            for (var c = 0; c < a.ChunkCount; c++)
                _snapshotChunkViews[ci++] = new ChunkView(a, c);
        }

        Volatile.Write(ref _chunkViewCount, ci);

        // Publish chunk counts last: readers use these as the fast-path
        // "view snapshot is current" signal. If they still see the old count,
        // they will take the lock and wait instead of observing stale views.
        for (var i = 0; i < _matchedArchetypeCount; i++)
            Volatile.Write(ref _archetypeChunkCounts[i], _snapshotArchetypes[i].ChunkCount);
    }

    private void RebuildCache()
    {
        var archetypes = _world.Archetypes; // sorted by signature
        var archCount = archetypes.Length;

        var matchCount = 0;
        for (var i = 0; i < archCount; i++)
        {
            if (Matches(archetypes[i]))
                matchCount++;
        }

        if (_snapshotArchetypes.Length < matchCount)
        {
            var newLen = Math.Max(matchCount, _snapshotArchetypes.Length == 0 ? 4 : _snapshotArchetypes.Length * 2);
            Array.Resize(ref _snapshotArchetypes, newLen);
            Array.Resize(ref _archetypeChunkCounts, newLen);
        }

        // Matched archetypes in world order.
        var ai = 0;
        for (var i = 0; i < archCount; i++)
        {
            if (Matches(archetypes[i]))
                _snapshotArchetypes[ai++] = archetypes[i];
        }

        // Clear trailing slots (previous entries beyond new matchCount).
        for (var i = matchCount; i < _matchedArchetypeCount; i++)
            _snapshotArchetypes[i] = null!;

        Volatile.Write(ref _matchedArchetypeCount, ai);
        RebuildChunkViews();
        Volatile.Write(ref _lastArchetypeCount, archCount);
    }

    /// <summary>Tests whether a single archetype matches this query's filter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Matches(Archetype archetype)
    {
        var archMask = archetype.Signature.ComponentMask;

        // Required: archetype must have all required components.
        if (!_requiredMask.IsZero() && !archMask.IsSupersetOf(_requiredMask))
            return false;

        // Excluded: archetype must have none of the excluded components.
        if (!_excludedMask.IsZero() && archMask.Intersects(_excludedMask))
            return false;

        // Fallback: check components with IDs >= 512 (not covered by 512-bit mask).
        var required = _filter.Required.AsSpan();
        for (var i = 0; i < required.Length; i++)
        {
            if ((uint)required[i].Value >= 512 && !archetype.Signature.Contains(required[i]))
                return false;
        }

        // Exact: archetype must have exactly the required components (no extras).
        if (_filter.Exact && archetype.Signature.Count != required.Length)
            return false;

        var excluded = _filter.Excluded.AsSpan();
        for (var i = 0; i < excluded.Length; i++)
        {
            if ((uint)excluded[i].Value >= 512 && archetype.Signature.Contains(excluded[i]))
                return false;
        }

        // Any: if no "any" filter, it's a match.
        var any = _filter.Any.AsSpan();
        if (any.Length == 0)
            return true;

        // Fast any-check via 512-bit mask.
        if (!_anyMask.IsZero() && archMask.Intersects(_anyMask))
            return true;

        // Slow any-check for ids >= 512.
        for (var i = 0; i < any.Length; i++)
        {
            if (archetype.Signature.Contains(any[i]))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ComponentMask ComputeFilterMask(ReadOnlySpan<ComponentType> components)
    {
        var builder = new MaskBuilder();
        for (var i = 0; i < components.Length; i++)
        {
            builder.SetBit(components[i].Value);
        }
        return builder.ToMask();
    }

    // ──────────────────────────────────────────────
    //  Fingerprint sort cache (for OrderByEntityId)
    //  Pure-function validation: reads archetype entity storage
    //  directly, no separate scratch buffer needed.
    // ──────────────────────────────────────────────

    // SplitMix64 golden ratio constant.
    private const ulong SplitMix64K = 0x9E3779B97F4A7C15UL;

    /// <summary>
    /// Cached result of materialize + sort by <see cref="Entity.Id"/>.
    /// Validated by the entity count (the array length) + salted SplitMix64 fingerprint.
    /// Stores ascending order; descending enumeration reverses iteration direction.
    /// </summary>
    private sealed class EntityIdSortCache
    {
        public Entity[] Entities = null!;
        public ulong Fingerprint;
    }

    private EntityIdSortCache? _entityIdSortCache;
    // Random salt per QueryCache instance prevents deterministic structural collisions.
    // Non-deterministic across runs, but collision probability is 2^-64 per access,
    // which is acceptable for debug UI / serialization use case.
    private readonly ulong _salt = (ulong)Random.Shared.NextInt64() | 1UL;

    /// <summary>
    /// Tries to retrieve the cached sorted entity array for the matched
    /// entities, identified by their <paramref name="count"/> and
    /// <paramref name="fingerprint"/> (<see cref="ComputeFingerprint"/>).
    /// On a miss the caller materializes, sorts and calls <see cref="SetEntityIdSortCache"/>.
    /// </summary>
    internal bool TryGetEntityIdSortCache(int count, ulong fingerprint, out Entity[] entities)
    {
        var cache = Volatile.Read(ref _entityIdSortCache);
        if (cache is null || cache.Entities.Length != count || cache.Fingerprint != fingerprint)
        {
            entities = null!;
            return false;
        }

        entities = cache.Entities;
        return true;
    }

    /// <summary>
    /// Replaces the sort cache with a new sorted array and its fingerprint.
    /// Caller provides a sorted ascending array; ownership transfers to the cache.
    /// Must NOT be a pool-rented array.
    /// </summary>
    internal void SetEntityIdSortCache(ulong fingerprint, Entity[] sortedEntities)
    {
        var cache = new EntityIdSortCache
        {
            Entities = sortedEntities,
            Fingerprint = fingerprint
        };
        Volatile.Write(ref _entityIdSortCache, cache);
    }

    /// <summary>
    /// Reads all entities of the matched archetypes and returns their salted
    /// SplitMix64 fingerprint. Zero allocation: reads archetype storage chunk by chunk.
    /// </summary>
    internal ulong ComputeFingerprint(Archetype[] archetypes, int archCount)
    {
        var salt = _salt;
        ulong fp = 0;

        for (var a = 0; a < archCount; a++)
        {
            var arch = archetypes[a];
            for (var chunk = 0; chunk < arch.ChunkCount; chunk++)
            {
                foreach (var e in arch.GetChunkEntities(chunk))
                {
                    var seed = ((ulong)(uint)e.Id | ((ulong)(uint)e.Version << 32)) ^ salt;
                    var x = seed + SplitMix64K;
                    var z = x;
                    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                    fp ^= z ^ (z >> 31);
                }
            }
        }

        return fp;
    }
}
