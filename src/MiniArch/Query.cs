using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;

namespace MiniArch;

/// <summary>
/// Entity-only query facade that supports direct foreach enumeration
/// and chunk-level batch access.
///
/// <para><b>Iteration order contract</b>:</para>
/// <list type="bullet">
///   <item><b>Archetype order</b> — matched archetypes are sorted
///   lexicographically by their component type identities. Each signature's
///   identities are sorted ordinally before comparison. For distinct type
///   identities, unrelated worlds' component registration order does not
///   affect this order.</item>
///   <item><b>Entity order within an archetype</b> — entities are iterated
///   in their physical storage order: new entities are appended to the end;
///   entity removal (Destroy / component removal) uses swap-remove (the last
///   entity fills the vacated slot), which reorders survivors deterministically.</item>
///   <item><b>All access paths consistent</b> — <c>foreach</c> and
///   <see cref="GetChunks"/> → <see cref="ChunkView.GetEntities"/> produce
///   the same entity order, which is also the order in which
///   <see cref="World.Destroy(in QueryDescription)"/> frees entities.</item>
///   <item><b>Deterministic</b> — given the same world state and sequence of
///   structural changes, the iteration order is identical regardless of
///   component registrations in other worlds (verified by
///   <c>QueryOrderingTests</c> and <c>WorldSnapshotTests</c>).</item>
/// </list>
/// <para>
/// If you need an iteration order that is independent of structural change
/// history, use <see cref="OrderByEntityId"/>,
/// <see cref="OrderByEntityIdDescending"/>, or
/// <see cref="OrderByComponent{T}(Comparison{T})"/>.
/// </para>
/// <para>
/// Entity enumeration and chunk views are unchecked borrows. Do not perform a
/// structural change (Create, Clone(Entity), Destroy, Add, Remove, CommandStream
/// Submit/Replay) or RestoreState until enumeration and all derived spans have
/// ended. Violating this contract can invalidate cached rows and counts.
/// </para>
/// </summary>
public readonly struct Query
{
    private readonly MiniArch.Core.QueryCache _query;

    internal Query(MiniArch.Core.QueryCache query)
    {
        _query = query;
    }

    /// <summary>
    /// Returns the struct enumerator used by foreach.
    /// </summary>
    public QueryEnumerator GetEnumerator() => new(_query);

    /// <summary>
    /// Returns entities sorted by <see cref="Entity.Id"/>. The sorted array is
    /// cached on the query and reused while the matched entity set is unchanged;
    /// a cache miss allocates a new array. Every enumeration scans the matched
    /// entities to check the cache.
    /// </summary>
    public OrderedEntityQuery OrderByEntityId() => new OrderedEntityQuery(_query, descending: false);

    /// <summary>
    /// Returns entities sorted by <see cref="Entity.Id"/> in descending order.
    /// Shares the sorted-array cache of <see cref="OrderByEntityId"/>.
    /// </summary>
    public OrderedEntityQuery OrderByEntityIdDescending() => new OrderedEntityQuery(_query, descending: true);

    /// <summary>
    /// Returns entities sorted by component <typeparamref name="T"/> with
    /// <paramref name="comparison"/>; entities with equal keys are ordered by
    /// <see cref="Entity.Id"/>. For descending keys reverse the comparison,
    /// <c>(a, b) =&gt; comparison(b, a)</c>. Each call allocates one small
    /// comparison delegate (keep the returned query to avoid it); each
    /// enumeration reads the values into a pooled buffer and sorts it without
    /// allocating.
    /// </summary>
    public OrderedComponentQuery<T> OrderByComponent<T>(Comparison<T> comparison)
        where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(comparison);
        return new OrderedComponentQuery<T>(_query, ComponentSortEntry<T>.Order(comparison));
    }

    // ================================================================
    //  Batch / chunk-level API
    // ================================================================

    /// <summary>
    /// Gets matched chunks as a span for batch component access.
    /// Use <c>foreach (var chunk in query.GetChunks())</c>.
    /// Zero-copy, JIT-optimized span iteration. Do not perform entity-storage
    /// structural changes until the returned span and all derived spans are discarded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<ChunkView> GetChunks() => _query.GetChunkViewSpan();

    // ================================================================
    //  Chunk-level iteration (sequential + parallel)
    // ================================================================

    /// <summary>
    /// Iterates matched chunks sequentially. Zero-alloc if the delegate is cached by the caller.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ForEachChunk(ChunkAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var chunks = _query.GetChunkViewSpan();
        for (var i = 0; i < chunks.Length; i++)
            action(chunks[i]);
    }

    /// <summary>
    /// Iterates matched chunks sequentially using a struct <c>IChunkForEach</c>
    /// implementation. The JIT specialises the call site for the concrete
    /// <typeparamref name="TForEach"/> type, devirtualising
    /// <see cref="IChunkForEach.OnChunk"/> and removing the delegate
    /// allocation that the <see cref="ChunkAction"/>-based overload incurs
    /// when its lambda is not cached.
    /// <para>
    /// <typeparamref name="TForEach"/> is passed by <c>ref</c> so that
    /// mutable accumulator fields on the struct are visible across chunks:
    /// <code>
    /// var job = new SumJob();
    /// query.ForEachChunk(ref job);
    /// return job.Total;
    /// </code>
    /// </para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ForEachChunk<TForEach>(ref TForEach forEach)
        where TForEach : struct, IChunkForEach
    {
        var chunks = _query.GetChunkViewSpan();
        for (var i = 0; i < chunks.Length; i++)
            forEach.OnChunk(chunks[i]);
    }

    /// <summary>
    /// Iterates matched chunks in parallel across worker threads.
    /// The matched rows are cut into ranges of at most
    /// ceil(rows / <see cref="Environment.ProcessorCount"/>) rows. A range never spans
    /// two chunks, so the callback may receive a sub-range of a chunk; empty chunks
    /// are not called back.
    /// Callback failures are always rethrown as an <see cref="AggregateException"/>.
    /// Safe for component value reads/writes via <c>chunk.GetSpan&lt;T&gt;()</c>.
    /// NOT safe for structural changes (Add/Remove/Create/Destroy) — collect entity ids
    /// and apply via <see cref="MiniArch.Core.CommandStream"/> after this call returns.
    /// <para>
    /// This overload delegates to <see cref="ForEachChunkParallel{TForEach}(TForEach)"/>
    /// via the <see cref="ActionChunkForEach"/> adapter, so the parallelism
    /// logic is not duplicated.
    /// </para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ForEachChunkParallel(ChunkAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ForEachChunkParallel(new ActionChunkForEach(action));
    }

    /// <summary>
    /// Iterates matched chunks in parallel using a struct <c>IChunkForEach</c>
    /// implementation. Same parallelism strategy as the delegate-based
    /// <see cref="ForEachChunkParallel(ChunkAction)"/> overload, but the inner
    /// <see cref="IChunkForEach.OnChunk"/> call is devirtualised to the
    /// concrete <typeparamref name="TForEach"/> type.
    /// <para>
    /// <typeparamref name="TForEach"/> is passed by value; all callbacks in a
    /// parallel call share one copy. Mutating struct fields from
    /// <see cref="IChunkForEach.OnChunk"/> is a data race on that copy and the
    /// caller's original variable is never updated. To produce visible results,
    /// write to external shared state (e.g.
    /// <c>ConcurrentBag&lt;T&gt;</c>), thread-local storage with explicit merge,
    /// or a thread-safe collector.
    /// </para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ForEachChunkParallel<TForEach>(TForEach forEach)
        where TForEach : struct, IChunkForEach
    {
        ParallelQueryRunner.Run(_query.GetChunkViewSpan(), forEach);
    }

    /// <summary>
    /// Adapter that bridges <see cref="ChunkAction"/> delegates into
    /// <see cref="IChunkForEach"/>, enabling the delegate-based
    /// <see cref="ForEachChunkParallel(ChunkAction)"/> to reuse the
    /// struct-generic parallelism logic without duplicating it.
    /// </summary>
    private readonly struct ActionChunkForEach(ChunkAction _action) : IChunkForEach
    {
        public void OnChunk(ChunkView chunk) => _action(chunk);
    }
}

/// <summary>Delegate for chunk-level iteration.</summary>
public delegate void ChunkAction(ChunkView chunk);

/// <summary>
/// Zero-allocation chunk-level iteration interface. Implement this on a
/// <c>struct</c> and pass an instance to
/// <see cref="Query.ForEachChunk{TForEach}(ref TForEach)"/> or
/// <see cref="Query.ForEachChunkParallel{TForEach}(TForEach)"/>: the JIT
/// specialises the call site for the concrete struct type, devirtualising
/// <see cref="OnChunk"/> and eliding the delegate allocation that the
/// <see cref="ChunkAction"/>-based overloads incur when their lambda is not
/// cached by the caller.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sequential usage</b> (<c>ref</c> parameter): the job struct is passed
/// by reference, so mutable fields on the struct are visible across chunks
/// (useful for accumulators).
/// </para>
/// <para>
/// <b>Parallel usage</b> (by-value parameter): all callbacks in one parallel
/// call share a copy of the struct. Mutating fields from <see cref="OnChunk"/>
/// is a data race on that copy and the caller&#39;s variable is never updated.
/// To produce visible results, write to external shared state, thread-local storage with explicit
/// merge, or a thread-safe collector.
/// </para>
/// </remarks>
public interface IChunkForEach
{
    /// <summary>
    /// Processes one matched chunk, or a row range of it under
    /// <see cref="Query.ForEachChunkParallel{TForEach}(TForEach)"/>. Reads/writes happen via
    /// <see cref="ChunkView.GetSpan{T}"/> / <see cref="ChunkView.TryGetSpan{T}"/>.
    /// </summary>
    void OnChunk(ChunkView chunk);
}

/// <summary>
/// Struct enumerator over entities.
/// </summary>
public struct QueryEnumerator
{
    private readonly MiniArch.Core.Archetype[] _archetypes;
    private readonly int _archetypeCount;
    private int _archetypeIndex;
    private int _chunkIndex;
    private int _rowIndex;
    private Entity[]? _entities; // entity array of the current chunk
    private int _count;          // live rows of the current chunk
    private Entity _current;

    internal QueryEnumerator(MiniArch.Core.QueryCache query)
    {
        _archetypes = query.GetArchetypeArray(out var archetypeCount);
        _archetypeCount = archetypeCount;
        _archetypeIndex = -1;
        _chunkIndex = 0;
        _rowIndex = -1;
        _entities = null;
        _count = 0;
        _current = default;
    }

    /// <summary>
    /// Gets the current entity.
    /// </summary>
    public Entity Current => _current;

    /// <summary>
    /// Advances to the next entity.
    /// </summary>
    public bool MoveNext()
    {
        _rowIndex++;
        if (_rowIndex < _count)
        {
            _current = _entities![_rowIndex];
            return true;
        }

        return MoveNextChunk();
    }

    // Moves to the first row of the next non-empty chunk, across archetypes.
    private bool MoveNextChunk()
    {
        while (true)
        {
            if (_entities is not null)
                _chunkIndex++;
            else if (++_archetypeIndex >= _archetypeCount)
                return false;

            var archetype = _archetypes[_archetypeIndex];
            var rows = _chunkIndex < archetype.ChunkCount ? archetype.GetChunkRowCount(_chunkIndex) : 0;
            if (rows == 0)
            {
                // Rows fill chunks front to back: the archetype has no more rows.
                _entities = null;
                _chunkIndex = 0;
                continue;
            }

            _entities = archetype.GetChunk(_chunkIndex).Entities;
            _count = rows;
            _rowIndex = 0;
            _current = _entities[0];
            return true;
        }
    }
}

/// <summary>
/// Entity-only ordered query facade over results sorted by <see cref="Entity.Id"/>. The sorted array
/// is cached on the query and rebuilt only when the matched entity set changes; see
/// <see cref="Query.OrderByEntityId"/>.
/// </summary>
public readonly struct OrderedEntityQuery
{
    private readonly MiniArch.Core.QueryCache _query;
    private readonly bool _descending;

    internal OrderedEntityQuery(MiniArch.Core.QueryCache query, bool descending)
    {
        _query = query;
        _descending = descending;
    }

    /// <summary>
    /// Returns the struct enumerator used by foreach.
    /// </summary>
    public OrderedEntityEnumerator GetEnumerator() => new(_query, _descending);
}

/// <summary>
/// Struct enumerator over entities sorted by <see cref="Entity.Id"/>.
/// Uses the sorted-array cache on the QueryCache, validated by the matched
/// entity count and a salted SplitMix64 fingerprint of the matched entities:
///   - hit: returns cached sorted array, no allocation
///   - miss: materialize + sort + cache
/// Cache stores ascending; descending iterates in reverse.
/// </summary>
public struct OrderedEntityEnumerator : IDisposable
{
    private readonly MiniArch.Core.QueryCache _query;
    private readonly bool _descending;
    private Entity[]? _entities;
    private int _count;
    private int _index;
    private bool _initialized;
    private Entity _current;

    internal OrderedEntityEnumerator(MiniArch.Core.QueryCache query, bool descending)
    {
        _query = query;
        _descending = descending;
        _entities = null;
        _count = 0;
        _index = -1;
        _initialized = false;
        _current = default;
    }

    /// <summary>
    /// Gets the current entity.
    /// </summary>
    public Entity Current => _current;

    /// <summary>
    /// Advances to the next sorted entity.
    /// Descending direction iterates backward from the end,
    /// so no Array.Reverse is needed.
    /// </summary>
    public bool MoveNext()
    {
        if (!_initialized)
            Initialize();

        if (_descending)
        {
            _index--;
            if (_index < 0)
                return false;
        }
        else
        {
            _index++;
            if (_index >= _count)
                return false;
        }

        _current = _entities![_index];
        return true;
    }

    /// <summary>
    /// Releases this enumerator's reference to the entity array.
    /// The array itself is owned by the QueryCache (cached sort result).
    /// </summary>
    public void Dispose()
    {
        _entities = null;
        _count = 0;
        _index = -1;
        _current = default;
    }

    private void Initialize()
    {
        _initialized = true;

        var archetypes = _query.GetArchetypeArray(out var archetypeCount);
        var count = 0;
        for (var i = 0; i < archetypeCount; i++)
            count += archetypes[i].EntityCount;

        if (count == 0)
            return;

        // ── Try fingerprint cache ──
        var fingerprint = _query.ComputeFingerprint(archetypes, archetypeCount);
        if (_query.TryGetEntityIdSortCache(count, fingerprint, out var cachedEntities))
        {
            _entities = cachedEntities;
            _count = count;
            _index = _descending ? count : -1;
            return;
        }

        // ── Miss: materialize + sort (ascending, for cache) ──
        var entities = GC.AllocateUninitializedArray<Entity>(count);
        _entities = entities;
        _count = count;

        var entityIndex = 0;
        for (var i = 0; i < archetypeCount; i++)
        {
            var archetype = archetypes[i];
            for (var chunk = 0; chunk < archetype.ChunkCount; chunk++)
            {
                var chunkEntities = archetype.GetChunkEntities(chunk);
                chunkEntities.CopyTo(entities.AsSpan(entityIndex));
                entityIndex += chunkEntities.Length;
            }
        }

        Array.Sort(entities, 0, count);

        // Store ascending in cache (descending handled by MoveNext direction)
        _query.SetEntityIdSortCache(fingerprint, entities);

        _index = _descending ? count : -1;
    }
}

/// <summary>
/// Entity query facade that sorts matching entities by component <typeparamref name="T"/>.
/// Internally batch-reads all T values in a single linear scan per chunk,
/// then sorts by the provided comparison, breaking ties by <see cref="Entity.Id"/>.
/// </summary>
public readonly struct OrderedComponentQuery<T> where T : unmanaged
{
    private readonly MiniArch.Core.QueryCache _query;
    private readonly Comparison<ComponentSortEntry<T>> _order;

    internal OrderedComponentQuery(MiniArch.Core.QueryCache query, Comparison<ComponentSortEntry<T>> order)
    {
        _query = query;
        _order = order;
    }

    /// <summary>
    /// Returns the struct enumerator used by foreach.
    /// </summary>
    public OrderedComponentEnumerator<T> GetEnumerator() => new(_query, _order);
}

/// <summary>
/// Struct enumerator over entities sorted by component <typeparamref name="T"/>.
/// </summary>
public struct OrderedComponentEnumerator<T> : IDisposable where T : unmanaged
{
    private readonly MiniArch.Core.QueryCache _query;
    private readonly Comparison<ComponentSortEntry<T>> _order;
    private ComponentSortEntry<T>[]? _entries;
    private int _count;
    private int _index;
    private bool _initialized;
    private Entity _current;

    internal OrderedComponentEnumerator(MiniArch.Core.QueryCache query, Comparison<ComponentSortEntry<T>> order)
    {
        _query = query;
        _order = order;
        _entries = null;
        _count = 0;
        _index = -1;
        _initialized = false;
        _current = default;
    }

    /// <summary>
    /// Gets the current entity.
    /// </summary>
    public Entity Current => _current;

    /// <summary>
    /// Advances to the next sorted entity.
    /// </summary>
    public bool MoveNext()
    {
        if (!_initialized)
            Initialize();

        _index++;
        if (_index >= _count)
            return false;

        _current = _entries![_index].Entity;
        return true;
    }

    /// <summary>
    /// Returns the rented sort buffer.
    /// </summary>
    public void Dispose()
    {
        var entries = _entries;
        if (entries is not null)
        {
            _entries = null;
            _count = 0;
            ArrayPool<ComponentSortEntry<T>>.Shared.Return(entries);
        }
    }

    private void Initialize()
    {
        _initialized = true;

        var archetypes = _query.GetArchetypeArray(out var archetypeCount);
        var count = 0;
        for (var i = 0; i < archetypeCount; i++)
            count += archetypes[i].EntityCount;

        if (count == 0)
            return;

        var componentType = Core.Component<T>.ComponentType;

        // Fail-fast: every matched archetype that holds rows must contain T.
        // Empty archetypes are skipped: they are allocation history, not world
        // state (Load and a lockstep replica may not have them), so they must
        // not decide whether the call throws.
        for (var i = 0; i < archetypeCount; i++)
        {
            if (archetypes[i].EntityCount != 0 &&
                !archetypes[i].TryGetComponentIndex(componentType, out _))
            {
                throw new InvalidOperationException(
                    $"Cannot sort by '{typeof(T).Name}': archetype {i} lacks this component. " +
                    $"Add .With<{typeof(T).Name}>() to the QueryDescription.");
            }
        }

        var entries = ArrayPool<ComponentSortEntry<T>>.Shared.Rent(count);
        _entries = entries;
        _count = count;

        var index = 0;
        for (var i = 0; i < archetypeCount; i++)
        {
            var archetype = archetypes[i];
            if (archetype.EntityCount == 0)
                continue;
            var columnIndex = archetype.GetComponentIndexFast(componentType);
            for (var chunk = 0; chunk < archetype.ChunkCount; chunk++)
            {
                var entities = archetype.GetChunkEntities(chunk);
                var values = archetype.GetChunkComponentSpan<T>(chunk, columnIndex);
                for (var row = 0; row < entities.Length; row++)
                    entries[index++] = new ComponentSortEntry<T>(values[row], entities[row]);
            }
        }

        entries.AsSpan(0, count).Sort(_order);
    }
}

/// <summary>One entity and its sort key, as sorted by <see cref="Query.OrderByComponent{T}(Comparison{T})"/>.</summary>
internal readonly struct ComponentSortEntry<T>(T value, Entity entity) where T : unmanaged
{
    public readonly T Value = value;
    public readonly Entity Entity = entity;

    /// <summary>
    /// The order of <see cref="Query.OrderByComponent{T}(Comparison{T})"/>: the
    /// caller's comparison of component values, then <see cref="Entity.Id"/>.
    /// Ids are unique among live entities, so the order is total and does not
    /// depend on storage history or on the sort algorithm. The delegate is
    /// immutable, so concurrent and nested enumerations share it.
    /// </summary>
    /// <remarks>
    /// A <see cref="Comparison{T}"/> rather than an <see cref="IComparer{T}"/>:
    /// sorting with a comparer wraps it in a new delegate on every sort.
    /// </remarks>
    public static Comparison<ComponentSortEntry<T>> Order(Comparison<T> comparison) =>
        (x, y) =>
        {
            var order = comparison(x.Value, y.Value);
            return order != 0 ? order : x.Entity.Id.CompareTo(y.Entity.Id);
        };
}
