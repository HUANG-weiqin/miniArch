using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;

using MiniArch.Core;

namespace MiniArch;

/// <summary>
/// Owns entity storage and queries.
/// </summary>
/// <remarks>
/// <b>Threading model</b> (read the following before touching a World from
/// multiple threads):
/// <list type="bullet">
/// <item><b>Structural changes</b> —<see cref="CreateEmpty"/>, <see cref="Destroy(Entity)"/>,
/// <see cref="Destroy(ReadOnlySpan{Entity})"/>, <see cref="Destroy(in QueryDescription)"/>,
/// <see cref="Add{T}"/>, <see cref="Set{T}"/>, <see cref="Remove{T}"/>,
/// <see cref="Clone(Entity)"/> —are <b>not</b> thread-safe
/// and must be issued from a single thread (typically the main game thread)
/// or deferred through <c>CommandStream</c>.</item>
/// <item><b>Reads</b> —<see cref="Has{T}"/>, <see cref="Get{T}"/>,
/// <see cref="TryGet{T}"/>, query iteration via <c>ForEachChunkParallel</c> —
/// may run in parallel with other readers, but <b>not</b> concurrent with a
/// structural change. Snapshot the archetype list (via Query) before
/// dispatching parallel work.</item>
/// <item><b>Rollback snapshots</b> — <see cref="CaptureState"/>,
/// <see cref="RestoreState"/>, and <see cref="WorldStateSnapshot.Dispose"/> are
/// single-threaded lease operations and must not overlap any other access to
/// the same World.</item>
    /// <item><c>ReserveDeferredEntity</c> takes a lock and is safe to call from
    /// background threads (e.g. async snapshot building); this is the only
    /// write path that is internally synchronized. Multiple <c>CommandStream</c>
    /// instances must not concurrently reserve ids against the same world.</item>
/// </list>
/// </remarks>
public sealed partial class World : IDisposable
{
    private const int DefaultChunkCapacity = 128;
    internal const int MaxChunkCapacity = 1 << 20;

    private readonly Dictionary<Signature, Archetype> _archetypes = new();
    // Mask-keyed cache for zero-allocation archetype lookup on the Replay path.
    // Only populated for archetypes whose ComponentMask is canonical —i.e. every
    // component id is < 512 (PopCount(mask) == component count). Archetypes with
    // high-id components are intentionally absent from this cache and always go
    // through the Signature-keyed dictionary above, preserving the library's
    // "arbitrary component id range" contract.
    private readonly Dictionary<ComponentMask, Archetype> _archetypeByMask = new();

    // Hash-keyed cache for non-canonical masks (component ids >= 512).
    // Avoids allocating a Signature object on repeated lookup. Each bucket
    // holds archetypes whose normalized component set produced the same hash;
    // collisions are rare but handled via full SequenceEqual.
    private readonly Dictionary<int, List<Archetype>> _archetypeByHash = new();

    // Reused scratch for the Replay pre-scan pass (counts Creates per archetype
    // so we can pre-size archetype storage and avoid per-Create doubling
    // allocations). Cleared at the start of every Replay call; never allocated
    // per-call in steady state.
    private readonly Dictionary<Archetype, int> _replayCreateCounts = new();

    // Reused scratch for batched destroy grouping. Structural mutation is single-threaded,
    // so the World can own this scratch just like _destroyOrderScratch.
    private int[] _destroyRowMarks = [];
    private int _destroyRowMarkGen;

    // World-owned batch destroy scratch, allocated on first use and reused afterward.
    private Archetype[] _destroyGroupArchetypes = [];
    private int[] _destroyGroupCounts = [];
    private int[] _destroyGroupFirstCandidate = [];
    private int[] _destroyCandidateNext = [];
    private int[] _destroyCandidateRows = [];
    private int[] _destroyCompactRows = [];
    private bool[] _destroyFullGroups = [];

    /// <summary>
    /// Incremented on every <see cref="ReleaseReservedEntity"/> and
    /// <see cref="TryReleaseReserved"/> call. Used by <see cref="CommandStream"/>
    /// as an epoch guard to avoid scanning pending batches on the normal Submit path.
    /// </summary>
    internal int ReservedReleaseEpoch;

    // Not part of a snapshot: a restored allocator may reuse the same
    // (id, version), but commands recorded on the old timeline must not.
    internal ulong CommandTimeline = 1;

    internal int _reservedCount;
#if DEBUG
    internal int _deferredEpoch;
#endif

    // Placeholder —local real entity mapping for FrameDelta replay.
    // Indexed by placeholder seq (Entity.Version when Id == -1).
    // Reused across ReplayCore calls —never allocated per-call in steady state.
    // mapLen resets to 0 at the start of each ReplayCore call to prevent stale
    // mappings from previous frames leaking into the current replay.
    private Entity[] _replayPlaceholderMap = [];
    // Number of valid entries in _replayPlaceholderMap (power-of-two array length).
    // Snapshot by Replay() to populate the internal mapping for TryResolvePlaceholder.
    private int _replayMapCount;

    private EntityRecord[] _records;
    private int _entitySlotCount;
    private Dictionary<QueryDescription, MiniArch.Core.QueryCache> _queries = new();
    private Archetype[] _archetypeSnapshot = Array.Empty<Archetype>();
    private readonly int _chunkCapacity;
    private int[] _freeIds;
    private int _freeIdCount;

    private volatile int _createArchetypeCacheGeneration;
    private readonly List<Entity> _destroyOrderScratch;
    private int[] _destroyVisitedGen = [];
    private int _destroyCurrentGen;

    private bool _disposed;

#if DEBUG
    // Tracks whether a structural change (Create/Destroy/Add/Remove) is in
    // progress. Used by AssertNoStructChange() to catch query iteration during
    // structural changes in DEBUG builds. Single-threaded; no Interlocked needed.
    private int _structureChangeInProgress;

    internal int DebugStructureChangeInProgress => _structureChangeInProgress;
#endif

    /// <summary>
    /// Creates a world.
    /// </summary>
    public World(int chunkCapacity = DefaultChunkCapacity, int entityCapacity = 64)
    {
        if (chunkCapacity <= 0 || chunkCapacity > MaxChunkCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkCapacity),
                $"Chunk capacity must be in the range [1, {MaxChunkCapacity}].");
        }

        if (entityCapacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entityCapacity), "Entity capacity must be non-negative.");
        }

        _chunkCapacity = chunkCapacity;
        _records = new EntityRecord[entityCapacity];
        _entitySlotCount = 0;
        _freeIds = entityCapacity == 0 ? [] : new int[entityCapacity];
        _destroyOrderScratch = new List<Entity>();
    }

    /// <summary>
    /// Releases owned runtime state.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _archetypes.Clear();
        _archetypeByMask.Clear();
        _archetypeByHash.Clear();
        _replayCreateCounts.Clear();
        _destroyRowMarks = [];
        _destroyRowMarkGen = 0;
        _destroyGroupArchetypes = [];
        _destroyGroupCounts = [];
        _destroyGroupFirstCandidate = [];
        _destroyCandidateNext = [];
        _destroyCandidateRows = [];
        _destroyCompactRows = [];
        _destroyFullGroups = [];
        _queries.Clear();
        _archetypeSnapshot = Array.Empty<Archetype>();
        _entitySlotCount = 0;
        _records = Array.Empty<EntityRecord>();
        _freeIdCount = 0;
        _reservedCount = 0;
        _destroyVisitedGen = [];
        _destroyCurrentGen = 0;
        _replayPlaceholderMap = [];
        _replayMapCount = 0;
        _stateSnapshotPool.Clear();
        ClearCreateArchetypeCache();
        _createArchetypeCacheGeneration = int.MaxValue;
    }

    internal bool IsDisposed => _disposed;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssertNotDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    [Conditional("DEBUG")]
    internal void BeginStructChange()
    {
#if DEBUG
        _structureChangeInProgress++;
#endif
    }

    [Conditional("DEBUG")]
    internal void EndStructChange()
    {
#if DEBUG
        _structureChangeInProgress--;
#endif
    }

    [Conditional("DEBUG")]
    internal void AssertNoStructChange()
    {
#if DEBUG
        Debug.Assert(_structureChangeInProgress == 0,
            "Structural change detected during query iteration! " +
            "Query iteration and structural changes (Create/Destroy/Add/Set/Remove) " +
            "must not overlap in the same thread. Snapshot the query before parallel work.");
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AssertAlive(Entity entity)
    {
        if ((uint)entity.Id >= (uint)_entitySlotCount)
            throw new InvalidOperationException(
                $"Entity {entity} is not alive: id {entity.Id} exceeds current slot count ({_entitySlotCount}). " +
                "This entity was never created or the handle is corrupt. " +
                "Use World.IsAlive() before accessing an entity if you are unsure.");
        ref var record = ref _records[entity.Id];
        if (!record.IsOccupied)
            throw new InvalidOperationException(
                $"Entity {entity} is not alive: slot {entity.Id} is not occupied. " +
                "The entity may have been destroyed. Use World.IsAlive() to check.");
        if (record.Version != entity.Version)
            throw new InvalidOperationException(
                $"Entity {entity} is not alive: version mismatch (current: {record.Version}, expected: {entity.Version}). " +
                "The entity handle is stale—it was destroyed and the slot has been reused. " +
                "Use World.IsAlive() to obtain a fresh entity handle.");
    }

    /// <summary>
    /// Gets the entity metadata capacity.
    /// </summary>
    public int EntityCapacity => _records.Length;

    /// <summary>
    /// Gets the number of currently alive entities.
    /// </summary>
    /// <remarks>
    /// This value is computed from internal counters and may be negative if
    /// invariants are temporarily violated (e.g., during rollback or replay).
    /// Use <c>Math.Max(0, world.EntityCount)</c> for display or allocation sizing.
    /// This property is O(1) and allocation-free.
    /// </remarks>
    public int EntityCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _entitySlotCount - _freeIdCount - _reservedCount;
        }
    }

    /// <summary>
    /// Gets a snapshot of world-level statistics.
    /// </summary>
    public WorldStats GetStats()
    {
        AssertNotDisposed();
        return new WorldStats(EntityCount, _records.Length, _freeIdCount, _archetypes.Count);
    }

    /// <summary>
    /// Gets archetype-level statistics for all archetypes.
    /// </summary>
    public ArchetypeStats[] GetArchetypeStats()
    {
        AssertNotDisposed();
        var result = new ArchetypeStats[_archetypes.Count];
        var i = 0;
        foreach (var arch in _archetypes.Values)
        {
            result[i++] = new ArchetypeStats(arch.EntityCount, arch.Capacity, arch.ComponentTypes.ToArray());
        }

        return result;
    }

    internal int ChunkCapacity => _chunkCapacity;

    internal int EntitySlotCount => _entitySlotCount;

    internal int ReservedCount => _reservedCount;

    internal ReadOnlySpan<EntityRecord> EntityRecords => _records.AsSpan(0, _entitySlotCount);

    internal Archetype[] Archetypes => Volatile.Read(ref _archetypeSnapshot);

    internal int ArchetypeCount => Volatile.Read(ref _archetypeSnapshot).Length;

    internal int ArchetypeCacheGeneration => _createArchetypeCacheGeneration;

    /// <summary>
    /// Creates a <see cref="ChangeWatch{TComponent, THandler}"/> that tracks value changes
    /// for component type <typeparamref name="TComponent"/>.
    /// </summary>
    /// <param name="query">Optional additional query filter. The watched
    /// <typeparamref name="TComponent"/> is always added as a required component.</param>
    public ChangeWatch<TComponent, THandler> Watch<TComponent, THandler>(QueryDescription? query = null)
        where TComponent : unmanaged, IEquatable<TComponent>
        where THandler : struct, IChangeHandler<TComponent>
    {
        AssertNotDisposed();
        var q = (query ?? default).With<TComponent>();
        return new ChangeWatch<TComponent, THandler>(q, default);
    }

    /// <summary>
    /// Creates a projected <see cref="ChangeWatch{TComponent, TValue, THandler}"/> that tracks
    /// projected value changes for component type <typeparamref name="TComponent"/>.
    /// </summary>
    /// <param name="query">Optional additional query filter. The watched
    /// <typeparamref name="TComponent"/> is always added as a required component.</param>
    public ChangeWatch<TComponent, TValue, THandler> Watch<TComponent, TValue, THandler>(QueryDescription? query = null)
        where TComponent : unmanaged
        where TValue : unmanaged, IEquatable<TValue>
        where THandler : struct, IChangeHandler<TComponent, TValue>
    {
        AssertNotDisposed();
        var q = (query ?? default).With<TComponent>();
        return new ChangeWatch<TComponent, TValue, THandler>(q, default);
    }

    /// <summary>
    /// Creates a <see cref="TransitionWatch{THandler}"/> that tracks structural transitions
    /// (entities entering/exiting <paramref name="filter"/>).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="filter"/> is empty.</exception>
    public TransitionWatch<THandler> Watch<THandler>(QueryDescription filter)
        where THandler : struct, ITransitionHandler
    {
        AssertNotDisposed();

        if (filter.RequiredTypes.Count == 0 && filter.ExcludedTypes.Count == 0 && filter.AnyTypes.Count == 0)
        {
            throw new ArgumentException(
                "TransitionWatch filter requires at least one component. " +
                "Use .With<T>(), .Without<T>(), or .WithAny<T>() on the QueryDescription to specify a component.",
                nameof(filter));
        }

        return new TransitionWatch<THandler>(filter, default);
    }

    /// <summary>
    /// Tries to read a component directly from an entity.
    /// </summary>
    public bool TryGet<T>(Entity entity, out T component) where T : unmanaged
    {
        AssertNotDisposed();
        if (!TryGetLocation(entity, out var info))
        {
            component = default!;
            return false;
        }

        var archetype = info.Archetype!;
        if (!archetype.TryGetComponentIndex(GetComponentType<T>(), out var componentIndex))
        {
            component = default!;
            return false;
        }

        component = archetype.GetComponentAt<T>(componentIndex, info.RowIndex);
        return true;
    }

    /// <summary>
    /// Checks whether an entity has a specific component.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has<T>(Entity entity) where T : unmanaged
    {
        AssertNotDisposed();
        if ((uint)entity.Id >= (uint)_entitySlotCount)
            return false;

        ref var record = ref _records[entity.Id];
        if (!record.IsOccupied || record.Version != entity.Version)
            return false;

        return record.Archetype!.TryGetComponentIndex(Component<T>.ComponentType, out _);
    }

    /// <summary>
    /// Gets a component of a live entity. Use <see cref="TryGet{T}"/> when the
    /// entity or the component may be absent.
    /// </summary>
    /// <exception cref="InvalidOperationException">The entity is not alive, or it does not have a component of type <typeparamref name="T"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get<T>(Entity entity) where T : unmanaged
    {
        AssertNotDisposed();
        AssertAlive(entity);
        ref var record = ref _records[entity.Id];
        var arch = record.Archetype!;
        if (!arch.TryGetComponentIndex(GetComponentType<T>(), out var componentIndex))
            ThrowComponentNotFound<T>(entity);
        return arch.GetComponentAt<T>(componentIndex, record.RowIndex);
    }

    /// <summary>
    /// Gets a component of a live entity by reference. The reference is invalid
    /// after any structural change.
    /// </summary>
    /// <exception cref="InvalidOperationException">The entity is not alive, or it does not have a component of type <typeparamref name="T"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRef<T>(Entity entity) where T : unmanaged
    {
        AssertNotDisposed();
        AssertAlive(entity);
        ref var record = ref _records[entity.Id];
        var arch = record.Archetype!;
        if (!arch.TryGetComponentIndex(GetComponentType<T>(), out var componentIndex))
            ThrowComponentNotFound<T>(entity);
        return ref arch.GetComponentRefAt<T>(componentIndex, record.RowIndex);
    }

    /// <summary>
    /// Creates a cached <see cref="EntityAccessor"/> for multiple component
    /// reads/writes on the same entity. The entity's (archetype,row) lookup
    /// is performed once; subsequent <see cref="EntityAccessor.Get{T}"/>,
    /// <see cref="EntityAccessor.Set{T}"/>, and <see cref="EntityAccessor.Has{T}"/>
    /// calls on the returned accessor skip the entity lookup entirely.
    /// </summary>
    /// <remarks>
    /// The returned accessor is an unchecked borrow. Discard it and any refs obtained
    /// from it before Create/Destroy/Add/Remove/RestoreState or any other
    /// entity-storage structural change.
    /// </remarks>
    public EntityAccessor Access(Entity entity)
    {
        AssertNotDisposed();
        if (!TryGetLocation(entity, out var info))
        {
            throw new InvalidOperationException(
                $"Entity '{entity}' is not alive. " +
                "Use World.IsAlive() to check before calling Access().");
        }

        return new EntityAccessor(info.Archetype!, info.RowIndex);
    }

    /// <summary>
    /// Clones one entity and all of its component data into a new entity.
    /// </summary>
    /// <param name="source">The entity to clone. Must be alive.</param>
    /// <returns>The cloned entity.</returns>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="source"/> is no longer alive.</exception>
    public Entity Clone(Entity source)
    {
        AssertNotDisposed();
        var sourceInfo = RequireLocation(source);
        var archetype = sourceInfo.Archetype!;
        var entity = CreateInArchetype(archetype, out var destRow);
        archetype.CopySharedComponentsFrom(sourceInfo.Archetype!, sourceInfo.RowIndex, destRow);
        return entity;
    }

    /// <summary>
    /// Creates an independent, <b>ID-preserving</b> deep copy of this world.
    /// Entity IDs, component data and free-list order are preserved. Embedded
    /// <see cref="Entity"/> values therefore refer to the corresponding cloned
    /// entities when those targets exist; they are not rewritten for an unrelated
    /// <see cref="World"/> with a different ID space.
    /// <para/>
    /// For persistence or cross-process use, prefer
    /// <see cref="Core.WorldSnapshot.Save"/> / <see cref="Core.WorldSnapshot.Load"/>,
    /// which also preserve entity IDs in a newly constructed world.
    /// For in-memory rollback, use <see cref="CaptureState"/> / <see cref="RestoreState"/>.
    /// </summary>
    public World Clone()
    {
        AssertNotDisposed();
        return WorldClone.Clone(this);
    }

    internal Archetype GetOrCreateArchetype(Signature signature)
    {
        if (_archetypes.TryGetValue(signature, out var archetype))
        {
            return archetype;
        }

        archetype = new Archetype(signature, ResolveComponentTypes(signature), _chunkCapacity);
        _archetypes.Add(signature, archetype);
        CacheArchetypeByMaskIfCanonical(signature, archetype);
        PublishArchetypeSnapshot(archetype);
        return archetype;
    }

    // Populate the mask cache. Only called when an archetype is freshly created,
    // so the single dictionary write is amortized across all subsequent lookups.
    // High-id archetypes (mask not canonical) are intentionally left out —see
    // the comment on _archetypeByMask.
    private void CacheArchetypeByMaskIfCanonical(Signature signature, Archetype archetype)
    {
        if (IsMaskCanonical(signature.ComponentMask, signature.Count))
        {
            _archetypeByMask[signature.ComponentMask] = archetype;
        }
    }

    // A ComponentMask is "canonical" for a signature when every component id is
    // representable in the 512-bit mask —i.e. the popcount of the mask equals
    // the component count. If any id is >= 512 its bit is dropped from the mask
    // and popcount would be smaller than the actual count, so the mask is not a
    // unique key for that set.
    internal static bool IsMaskCanonical(ComponentMask mask, int componentCount)
    {
        var bitCount = BitOperations.PopCount(mask.B0)
                     + BitOperations.PopCount(mask.B1)
                     + BitOperations.PopCount(mask.B2)
                     + BitOperations.PopCount(mask.B3)
                     + BitOperations.PopCount(mask.B4)
                     + BitOperations.PopCount(mask.B5)
                     + BitOperations.PopCount(mask.B6)
                     + BitOperations.PopCount(mask.B7);
        return bitCount == componentCount;
    }

    /// <summary>
    /// Unified archetype resolver. Hides the canonical/non-canonical bifurcation.
    /// </summary>
    /// <remarks>
    /// Canonical masks (all IDs &lt; 512) go through the fast <see cref="_archetypeByMask"/>
    /// dictionary. Non-canonical masks use a hash-bypass index (<see cref="_archetypeByHash"/>)
    /// to avoid allocating a <see cref="Signature"/> on repeated lookup.
    /// <para/>
    /// The input <paramref name="types"/> span is never modified — the non-canonical
    /// path copies to a scratch buffer for sorting.
    /// </remarks>
    internal Archetype GetOrCreateArchetype(ComponentMask mask, scoped ReadOnlySpan<ComponentType> types)
    {
        // ── Fast path: canonical mask (all IDs < 512) ──
        if (IsMaskCanonical(mask, types.Length))
        {
            if (_archetypeByMask.TryGetValue(mask, out var arch))
                return arch;

            // First-seen canonical: create Signature, populates both caches.
            return CreateArchetypeCore(types);
        }

        // ── Non-canonical path: some ID >= 512 (or duplicates) ──
        return GetOrCreateArchetypeNonCanonical(mask, types);
    }

    /// <summary>
    /// Handles non-canonical archetype resolution with zero-allocation on
    /// repeated lookup via a hash-bypass index.
    /// </summary>
    private Archetype GetOrCreateArchetypeNonCanonical(
        ComponentMask mask, ReadOnlySpan<ComponentType> types)
    {
        // Copy to scratch and normalize (sort + dedup).
        // The caller's span is never modified.
        ComponentType[]? rented = null;
        Span<ComponentType> scratch = types.Length <= 64
            ? stackalloc ComponentType[types.Length]
            : (rented = ArrayPool<ComponentType>.Shared.Rent(types.Length)).AsSpan(0, types.Length);
        try
        {
            types.CopyTo(scratch);
            var uniqueCount = SpanSorting.SortAndDeduplicate(scratch);
            var normalized = scratch[..uniqueCount];

            // After removing duplicates, the mask may now be canonical.
            // Defensive — CommandStream/Replay inputs are already deduplicated,
            // but the guarantee is cheap to uphold.
            if (IsMaskCanonical(mask, uniqueCount))
            {
                if (_archetypeByMask.TryGetValue(mask, out var arch))
                    return arch;
                return CreateArchetypeCore(normalized);
            }

            // True non-canonical: hash-bypass lookup (zero alloc on hit).
            var hash = SpanSorting.CombineHashCodes(normalized);
            if (_archetypeByHash.TryGetValue(hash, out var bucket))
            {
                foreach (var candidate in bucket)
                {
                    if (candidate.Signature.AsSpan().SequenceEqual(normalized))
                        return candidate;
                }
            }

            // Miss: create Signature (one-time allocation per unique set).
            var array = normalized.ToArray();
            var signature = Signature.CreateNormalized(array);
            var archetype = GetOrCreateArchetype(signature);

            // Add to hash cache.
            if (bucket is null)
            {
                bucket = new List<Archetype>(1);
                _archetypeByHash[hash] = bucket;
            }
            bucket.Add(archetype);

            return archetype;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<ComponentType>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Creates an Archetype from an unsorted, potentially-duplicated span.
    /// </summary>
    private Archetype CreateArchetypeCore(ReadOnlySpan<ComponentType> types)
    {
        if (types.Length == 0)
            return GetOrCreateArchetype(Signature.Empty);

        var array = types.ToArray();
        return GetOrCreateArchetype(new Signature(array));
    }

    private static Type[] ResolveComponentTypes(Signature signature)
    {
        var componentCount = signature.Count;
        if (componentCount == 0)
        {
            return Array.Empty<Type>();
        }

        var types = new Type[componentCount];
        var components = signature.AsSpan();
        for (var index = 0; index < componentCount; index++)
        {
            types[index] = ComponentRegistry.Shared.GetType(components[index]);
        }

        return types;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ComponentType GetComponentType<T>()
    {
        return Component<T>.ComponentType;
    }

    /// <summary>
    /// Attempts to resolve a placeholder entity (<c>Entity(-1, seq)</c>) to its real
    /// local entity ID after the most recent <see cref="CommandStream.Replay(FrameDelta, bool)"/> call.
    /// </summary>
    /// <remarks>
    /// <b>Placeholders are valid only against the replay that produced them.</b>
    /// A subsequent <see cref="CommandStream.Replay(FrameDelta, bool)"/> call replaces the
    /// internal mapping table, causing the same placeholder handle to resolve to a
    /// different real entity (or to fail if the seq is out of range).
    ///
    /// To safely refer to an entity across frames, resolve the placeholder immediately
    /// after replay via <see cref="CommandStream.Track"/> and <see cref="CommandStream.Replay(FrameDelta, bool)"/>.
    /// </remarks>
    /// <param name="placeholder">A placeholder handle (<c>Entity(-1, seq)</c>).</param>
    /// <param name="real">When this method returns, the resolved real entity;
    /// or <c>default</c> if the placeholder could not be resolved.</param>
    /// <returns><c>true</c> if the placeholder was resolved to a valid real entity;
    /// <c>false</c> if the placeholder is out of range or unmapped.</returns>
    internal bool TryResolvePlaceholder(Entity placeholder, out Entity real)
    {
        if (!placeholder.IsPlaceholder)
        {
            real = placeholder;
            return true;
        }

        var seq = placeholder.Version;
        if ((uint)seq >= (uint)_replayMapCount)
        {
            real = default;
            return false;
        }

        var mapped = _replayPlaceholderMap[seq];
        if (mapped.IsUnmappedSentinel)
        {
            real = default;
            return false;
        }

        real = mapped;
        return true;
    }

    internal unsafe void ReplayCore(FrameDelta delta)
    {
        AssertNotDisposed();

        // Pre-scan: size archetype storage and the entity record array up-front
        // so the main pass never hits a doubling resize on the hot Create path.
        PreScanForCapacity(delta);

        var map = _replayPlaceholderMap;
        var mapLen = 0;

        // Pin the backing buffer once for the entire replay. Every Create op
        // reads component data from this buffer via direct pointer arithmetic,
        // and Add/Set ops do the same —sharing one pin avoids per-op fixed
        // overhead.
        fixed (byte* bufPtr = delta._buffer)
        {
            var decoder = delta.GetDecoder();
            while (decoder.MoveNext())
            {
                switch (decoder.Kind)
                {
                    case DeltaOpKind.Reserve:
                    {
                        var raw = decoder.Entity;
                        if (raw.IsPlaceholder)
                        {
                            // Placeholder: allocate a fresh local id.
                            var real = ReserveDeferredEntityUnsafe();
                            EnsurePlaceholderMap(ref map, ref mapLen, raw.Version);
                            map[raw.Version] = real;
                        }
                        else
                        {
                            EnsureReplayReservation(raw);
                        }
                        break;
                    }

                    case DeltaOpKind.Release:
                        ReleaseReservedEntity(ResolveReplayEntity(decoder.Entity, map, mapLen));
                        break;

                    case DeltaOpKind.Create:
                    {
                        var placeholderMap = new ReadOnlySpan<Entity>(map, 0, mapLen);
                        ReplayCreateOpResolved(ResolveReplayEntity(decoder.Entity, map, mapLen), ref decoder, bufPtr, placeholderMap);
                        break;
                    }

                    case DeltaOpKind.Add:
                    case DeltaOpKind.Set:
                    {
                        var isAdd = decoder.Kind == DeltaOpKind.Add;
                        var entity = ResolveReplayEntity(decoder.Entity, map, mapLen);
                        var comp = decoder.ReadComponentType();
                        var dataSize = decoder.ReadVarint();
                        var dataStart = decoder.CurrentPosition;
                        _ = decoder.ReadBytes(dataSize);
                        var src = bufPtr + dataStart;

                        // Entity references must be resolved in a copy: a FrameDelta can
                        // be replayed into multiple worlds with different local IDs.
                        var pooled = EntityFieldResolver.GetOffsets(comp).Length > 0
                            ? ArrayPool<byte>.Shared.Rent(dataSize)
                            : null;
                        try
                        {
                            fixed (byte* pScratch = pooled)
                            {
                                if (pooled is not null)
                                {
                                    Unsafe.CopyBlockUnaligned(pScratch, src, (uint)dataSize);
                                    EntityFieldResolver.ResolveInPlace(
                                        new Span<byte>(pScratch, dataSize), comp,
                                        new ReadOnlySpan<Entity>(map, 0, mapLen));
                                    src = pScratch;
                                }

                                var loc = RequireLocation(entity);
                                if (isAdd)
                                    ApplyRawAdd(entity, loc, comp, src);
                                else
                                    ApplyRawSet(entity, loc, comp, src);
                            }
                        }
                        finally
                        {
                            if (pooled is not null)
                                ArrayPool<byte>.Shared.Return(pooled);
                        }
                        break;
                    }

                    case DeltaOpKind.Remove:
                    {
                        var entity = ResolveReplayEntity(decoder.Entity, map, mapLen);
                        var comp = decoder.ReadComponentType();
                        RemoveBoxed(entity, comp);
                        break;
                    }

                    case DeltaOpKind.Destroy:
                    {
                        var entity = ResolveReplayEntity(decoder.Entity, map, mapLen);
                        if (IsAlive(entity))
                            Destroy(entity);
                        break;
                    }

                    default:
                        throw new InvalidOperationException(
                            $"Unknown FrameDelta operation kind: 0x{(byte)decoder.Kind:X2}");
                }
            }
        }

        _replayPlaceholderMap = map;
        _replayMapCount = mapLen;
    }

    // ── Replay placeholder helpers ─────────────────────────────────────

    private static void EnsurePlaceholderMap(ref Entity[] map, ref int mapLen, int seq)
    {
        if (seq < mapLen) return;
        var newLen = map.Length == 0 ? 64 : map.Length;
        while (newLen <= seq) newLen *= 2;
        Array.Resize(ref map, newLen);
        for (var i = mapLen; i < newLen; i++)
            map[i] = new Entity(-1, -1); // IsUnmappedSentinel: not yet mapped
        mapLen = newLen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Entity ResolveReplayEntity(Entity wireEntity, Entity[] map, int mapLen)
    {
        if (wireEntity.Id >= 0) return wireEntity;
        if ((uint)wireEntity.Version >= (uint)mapLen ||
            map[wireEntity.Version].IsUnmappedSentinel)
            throw new InvalidOperationException(
                $"Unresolved placeholder entity seq={wireEntity.Version} in FrameDelta replay. " +
                "The delta is malformed: a placeholder appears without a preceding Reserve op.");
        return map[wireEntity.Version];
    }

    /// <summary>
    /// Walks the delta once (read-only) to count Creates per existing archetype
    /// and find the max entity id, then pre-sizes archetype storage and the
    /// entity record array. This eliminates the cascade of doubling allocations
    /// that would otherwise happen inside <see cref="Archetype.AddEntity"/> and
    /// <see cref="EnsureCapacity"/> on the hot Create path.
    /// </summary>
    /// <remarks>
    /// The pre-scan computes a ComponentMask per Create payload to identify the
    /// target archetype without allocating a Signature. Creates with non-canonical
    /// masks (any component id &gt;= 512) are skipped here and rely on the
    /// main pass's natural growth —they are rare and preserve the library's
    /// support for arbitrary component id ranges.
    /// </remarks>
    private void PreScanForCapacity(FrameDelta delta)
    {
        _replayCreateCounts.Clear();
        var maxEntityId = -1;

        var scanner = delta.GetDecoder();
        while (scanner.MoveNext())
        {
            switch (scanner.Kind)
            {
                case DeltaOpKind.Reserve:
                {
                    // Reserve allocates new entity slots. Track the id so the
                    // _records array is pre-grown for the coming Create.
                    // Cap per-PreScan growth to prevent OOM from malicious
                    // Reserve(Entity(2B, 1)) pre-growing _records to 2B entries.
                    var id = scanner.Entity.Id;
                    if (id >= 0 && id > maxEntityId)
                        maxEntityId = Math.Min(id, Math.Max(_records.Length * 2, 65536));
                    break;
                }

                case DeltaOpKind.Create:
                {
                    var id = scanner.Entity.Id;
                    if (id >= 0 && id > maxEntityId)
                        maxEntityId = Math.Min(id, Math.Max(_records.Length * 2, 65536));

                    var compCount = scanner.ReadVarint();
                    if (compCount <= 0) break;

                    var builder = new MaskBuilder();
                    for (var i = 0; i < compCount; i++)
                    {
                        builder.SetBit(scanner.ReadComponentType().Value);
                        var size = scanner.ReadVarint();
                        scanner.ReadBytes(size);
                    }

                    if (builder.BitsSet == compCount)
                    {
                        var mask = builder.ToMask();
                        if (_archetypeByMask.TryGetValue(mask, out var arch))
                        {
                            _replayCreateCounts[arch] =
                                _replayCreateCounts.GetValueOrDefault(arch, 0) + 1;
                        }
                    }
                    break;
                }

                case DeltaOpKind.Add:
                case DeltaOpKind.Set:
                    scanner.SkipData();
                    break;

                case DeltaOpKind.Remove:
                    scanner.ReadComponentType();
                    break;

                // Release / Destroy: entity must already exist.
                // Do NOT track maxEntityId — prevents OOM from malicious
                // Destroy(Entity(100M,1)) pre-growing _records.
            }
        }

        if (maxEntityId >= _records.Length)
        {
            EnsureCapacity(maxEntityId + 1);
        }

        foreach (var (arch, count) in _replayCreateCounts)
        {
            arch.EnsureCapacity(arch.EntityCount + count);
        }
    }

    /// <summary>
    /// Materializes a single Create op with a pre-resolved entity.
    /// The entity may have been resolved from a placeholder via
    /// <see cref="ResolveReplayEntity"/> in <see cref="ReplayCore"/>.
    /// </summary>
    private unsafe void ReplayCreateOpResolved(Entity entity, ref FrameDelta.OpDecoder decoder, byte* bufPtr,
        scoped ReadOnlySpan<Entity> placeholderMap)
    {
        var compCount = decoder.ReadVarint();

        if (compCount == 0)
        {
            MaterializeEmptyReservedEntity(entity);
            return;
        }

        // ComponentType is a 4-byte struct, so 32 entries cost 128 bytes of
        // stack per span (256 bytes total) —well within limits. Entities with
        // more components spill to ArrayPool, which is amortized zero-allocation.
        const int MaxStackComponents = 32;

        if (compCount <= MaxStackComponents)
        {
            Span<ComponentType> types = stackalloc ComponentType[compCount];
            Span<int> offsets = stackalloc int[compCount];
            Span<int> sizes = stackalloc int[compCount];
            ReplayCreateOpCore(ref decoder, bufPtr, entity, compCount, types, offsets, sizes, placeholderMap);
        }
        else
        {
            var poolTypes = ArrayPool<ComponentType>.Shared.Rent(compCount);
            var poolOffsets = ArrayPool<int>.Shared.Rent(compCount);
            var poolSizes = ArrayPool<int>.Shared.Rent(compCount);
            try
            {
                ReplayCreateOpCore(
                    ref decoder, bufPtr, entity, compCount,
                    poolTypes.AsSpan(0, compCount), poolOffsets.AsSpan(0, compCount),
                    poolSizes.AsSpan(0, compCount), placeholderMap);
            }
            finally
            {
                ArrayPool<ComponentType>.Shared.Return(poolTypes);
                ArrayPool<int>.Shared.Return(poolOffsets);
                ArrayPool<int>.Shared.Return(poolSizes);
            }
        }
    }

    /// <summary>
    /// Body of <see cref="ReplayCreateOpResolved"/>. Takes the scratch spans as scoped
    /// parameters so the stackalloc path can pass stack memory without the
    /// compiler worrying about escape.
    /// </summary>
    private unsafe void ReplayCreateOpCore(
        ref FrameDelta.OpDecoder decoder, byte* bufPtr,
        Entity entity, int compCount,
        scoped Span<ComponentType> types, scoped Span<int> offsets, scoped Span<int> sizes,
        scoped ReadOnlySpan<Entity> placeholderMap)
    {
        // One pass over the Create payload: read type, build mask, record the
        // data offset, advance past data. Data is written back below once the
        // archetype (and therefore the row) is known.
        var builder = new MaskBuilder();
        for (var i = 0; i < compCount; i++)
        {
            var t = decoder.ReadComponentType();
            types[i] = t;
            builder.SetBit(t.Value);

            var size = decoder.ReadVarint();
            sizes[i] = size;
            offsets[i] = decoder.CurrentPosition;
            decoder.ReadBytes(size);
        }

        var archetype = GetOrCreateArchetype(builder.ToMask(), types[..compCount]);

        // Write components into archetype columns, resolving embedded Entity
        // refs on the fly. We cannot mutate the delta buffer because the same
        // FrameDelta may be replayed into multiple worlds; instead, component
        // payloads that contain Entity fields are copied to a stack scratch,
        // resolved, and written from the scratch.
        var rowIndex = PlaceEntityInArchetype(entity, archetype);

        // Find the largest component that has Entity fields —that's the scratch
        // size needed. Hoist stackalloc out of the loop below.
        int scratchSize = 0;
        for (var i = 0; i < compCount; i++)
        {
            if (EntityFieldResolver.GetOffsets(types[i]).Length > 0 && sizes[i] > scratchSize)
                scratchSize = sizes[i];
        }

        if (scratchSize > 0)
        {
            // Use ArrayPool for large component payloads (>256 bytes) to avoid
            // StackOverflowException when a component is close to the 1 MB stack limit.
            // Small payloads keep the fast stackalloc path for performance.
            byte[]? pooledScratch = null;
            try
            {
                var scratchSpan = scratchSize > 256
                    ? (pooledScratch = ArrayPool<byte>.Shared.Rent(scratchSize)).AsSpan(0, scratchSize)
                    : stackalloc byte[scratchSize];

                fixed (byte* scratch = scratchSpan)
                {
                    for (var i = 0; i < compCount; i++)
                    {
                        var colIdx = archetype.GetComponentIndexFast(types[i]);
                        Debug.Assert(archetype._elementSizes[colIdx] == sizes[i],
                            $"Replay component data size mismatch: delta declares {sizes[i]} bytes " +
                            $"but archetype expects {archetype._elementSizes[colIdx]} bytes for " +
                            $"component {types[i].Value}. FrameDelta.Validate() must be called " +
                            $"before Replay() to prevent silent data corruption.");
                        var src = bufPtr + offsets[i];
                        if (EntityFieldResolver.GetOffsets(types[i]).Length > 0)
                        {
                            Unsafe.CopyBlockUnaligned(scratch, src, (uint)sizes[i]);
                            EntityFieldResolver.ResolveInPlace(
                                new Span<byte>(scratch, sizes[i]), types[i], placeholderMap);
                            src = scratch;
                        }
                        archetype.WriteComponentRaw(colIdx, rowIndex, src);
                    }
                }
            }
            finally
            {
                if (pooledScratch is not null)
                    ArrayPool<byte>.Shared.Return(pooledScratch);
            }
        }
        else
        {
            for (var i = 0; i < compCount; i++)
            {
                var colIdx = archetype.GetComponentIndexFast(types[i]);
                Debug.Assert(archetype._elementSizes[colIdx] == sizes[i],
                    $"Replay component data size mismatch: delta declares {sizes[i]} bytes " +
                    $"but archetype expects {archetype._elementSizes[colIdx]} bytes for " +
                    $"component {types[i].Value}. FrameDelta.Validate() must be called " +
                    $"before Replay() to prevent silent data corruption.");
                archetype.WriteComponentRaw(colIdx, rowIndex, bufPtr + offsets[i]);
            }
        }
    }

    /// <summary>
    /// Adds an entity to an archetype and records its location. Shared prologue
    /// for all MaterializeReservedEntity* variants.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PlaceEntityInArchetype(Entity entity, Archetype archetype)
    {
        var rowIndex = archetype.AddEntity(entity);
        ref var record = ref _records[entity.Id];
        // Only decrement if the entity was in reserved state
        // (Archetype==null, Version matches). Malformed deltas that Create
        // without a prior Reserve skip the increment, so don't decrement.
        if (!record.IsOccupied && record.Version == entity.Version)
            _reservedCount--;
        record.Archetype = archetype;
        record.RowIndex = rowIndex;
        return rowIndex;
    }

    /// <summary>
    /// Materializes a previously-reserved entity with no components. The entity
    /// must already have been reserved via <see cref="ReserveDeferredEntityUnsafe"/>
    /// or a Replay Reserve op —this method does not re-check reservation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MaterializeEmptyReservedEntity(Entity entity)
    {
        var archetype = GetOrCreateArchetype(Signature.Empty);
        PlaceEntityInArchetype(entity, archetype);
    }

    /// <summary>
    /// Materializes a reserved entity writing component data from a raw byte buffer.
    /// Avoids per-type store lookups —caller provides direct pointers.
    /// </summary>
    internal unsafe void MaterializeReservedEntityRaw(
        Entity entity, Archetype archetype,
        ReadOnlySpan<ComponentType> types,
        ReadOnlySpan<int> offsets,
        byte* buffer)
    {
        var rowIndex = PlaceEntityInArchetype(entity, archetype);

        for (var i = 0; i < types.Length; i++)
        {
            var colIdx = archetype.GetComponentIndexFast(types[i]);
            archetype.WriteComponentRaw(colIdx, rowIndex, buffer + offsets[i]);
        }
    }

    /// <summary>
    /// Materializes a reserved entity using caller-precomputed archetype columns.
    /// </summary>
    internal unsafe void MaterializeReservedEntityRawAtColumns(
        Entity entity, Archetype archetype,
        ReadOnlySpan<int> columnIndices,
        ReadOnlySpan<int> offsets,
        byte* buffer)
    {
        var rowIndex = PlaceEntityInArchetype(entity, archetype);

        for (var i = 0; i < columnIndices.Length; i++)
            archetype.WriteComponentRaw(columnIndices[i], rowIndex, buffer + offsets[i]);
    }

    /// <summary>
    /// Checks whether the given entity is still in reserved (pre-materialization)
    /// state: the slot is not occupied and its version matches the entity handle.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsSlotReserved(Entity entity)
    {
        if ((uint)entity.Id >= (uint)_entitySlotCount) return false;
        ref var record = ref _records[entity.Id];
        return !record.IsOccupied && record.Version == entity.Version;
    }


    // ──────────────────────────────────────────────
    //  Tier 1 in-memory rollback snapshot
    // ──────────────────────────────────────────────

    // Pool of recycled snapshot payloads. Each CaptureState pops one (or
    // constructs a new one when empty); each RestoreState pushes the payload
    // back. Public WorldStateSnapshot values are generation-stamped leases,
    // so stale copies cannot consume a payload after it is reused. Pool size
    // self-stabilises at the peak number
    // of simultaneously live snapshots, so a GGPO-style N-frame rollback
    // window pays zero allocation in steady state.
    //
    // A stack is chosen over a single spare slot so that
    // callers may capture multiple frames ahead before restoring them out of
    // order on misprediction - the previous single-spare design silently
    // broke at rollback depth > 1.
    private readonly Stack<WorldStateSnapshotPayload> _stateSnapshotPool = new();

    /// <summary>
    /// Captures the world's current mutable state into an opaque handle
    /// for later rollback via <see cref="RestoreState"/>.
    /// <para/>
    /// Multiple snapshots may be live simultaneously; each call returns an
    /// independent handle drawn from the world's pool. In steady state
    /// (warm pool sized to peak concurrent usage) this method allocates zero
    /// GC memory. Suitable for GGPO-style 60fps frame save/restore cycles at
    /// &lt;1000 entities, including rollback windows deeper than 1 frame.
    /// Restore the returned lease, or dispose it when evicting an unconsumed
    /// checkpoint so its pooled payload can be reused.
    /// </summary>
    public WorldStateSnapshot CaptureState()
    {
        AssertNotDisposed();
        if (_reservedCount != 0)
            throw new InvalidOperationException(
                "Cannot CaptureState while entity ids are reserved. Submit or Clear the pending reservations first.");

        var snap = _stateSnapshotPool.Count > 0
            ? _stateSnapshotPool.Pop()
            : new WorldStateSnapshotPayload();
        var generation = snap.BeginLease();

        // Records
        snap.Records = WorldStateSnapshotPayload.GrowDiscarding(snap.Records, _entitySlotCount);
        Array.Copy(_records, snap.Records, _entitySlotCount);
        snap.EntitySlotCount = _entitySlotCount;

        // Free ids
        snap.FreeIds = WorldStateSnapshotPayload.GrowDiscarding(snap.FreeIds, _freeIdCount);
        Array.Copy(_freeIds, snap.FreeIds, _freeIdCount);
        snap.FreeIdCount = _freeIdCount;

        // Per-archetype data. _archetypes never removes entries, so its
        // enumeration order is creation order and entry i always backs the
        // same archetype. Empty archetypes keep their entry (Count = 0) so
        // pooled buffers never shift to an archetype of a different shape;
        // growing must therefore preserve the existing entries.
        if (snap.ArchetypeBackups.Length < _archetypes.Count)
            Array.Resize(ref snap.ArchetypeBackups, _archetypes.Count);
        var backupIdx = 0;
        foreach (var arch in _archetypes.Values)
            snap.ArchetypeBackups[backupIdx++].CaptureFrom(arch);
        snap.ArchetypeBackupCount = backupIdx;

        snap.SourceWorld = this;
        return new WorldStateSnapshot(snap, generation);
    }

    /// <summary>
    /// Restores the world to a previously captured state. The snapshot is
    /// recycled internally and should not be used after this call: its
    /// <see cref="WorldStateSnapshot.IsRecycled"/> flag becomes <c>true</c>
    /// and its payload is returned to the world's pool for reuse by the next
    /// <see cref="CaptureState"/>.
    /// <para/>
    /// Archetypes are retained and reset in place, so cached create and
    /// transition destinations remain valid. Query views refresh as needed
    /// when their storage shape changes.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="snapshot"/> has already been restored
    /// (its <see cref="WorldStateSnapshot.IsRecycled"/> is <c>true</c>).
    /// </exception>
    public void RestoreState(WorldStateSnapshot snapshot)
    {
        AssertNotDisposed();
        if (!snapshot.TryGetLivePayload(out var snap))
        {
            throw new InvalidOperationException(
                "Cannot RestoreState: the snapshot has already been restored " +
                "(or was never produced by CaptureState). Call CaptureState to " +
                "obtain a fresh handle before restoring.");
        }

        if (!ReferenceEquals(snap.SourceWorld, this))
        {
            throw new InvalidOperationException(
                "RestoreState: snapshot was captured from a different World instance. " +
                "Snapshots are tied to their originating world and cannot be shared.");
        }

        var nextTimeline = checked(CommandTimeline + 1);

        // Records
        if (_records.Length < snap.EntitySlotCount)
            Array.Resize(ref _records, snap.EntitySlotCount);
        Array.Copy(snap.Records, _records, snap.EntitySlotCount);
        _entitySlotCount = snap.EntitySlotCount;

        // Free ids
        if (_freeIds.Length < snap.FreeIdCount)
            Array.Resize(ref _freeIds, snap.FreeIdCount);
        Array.Copy(snap.FreeIds, _freeIds, snap.FreeIdCount);
        _freeIdCount = snap.FreeIdCount;

        // CaptureState rejects outstanding reservations, so the restored slot
        // table has none; no need to rescan it.
        _reservedCount = 0;
        AssertNoReservedSlots();

        // Reset all archetypes to empty, then restore backed-up ones.
        // This handles prediction-created archetypes that have no backup.
        foreach (var arch in _archetypes.Values)
            arch.ResetCount();

        for (var i = 0; i < snap.ArchetypeBackupCount; i++)
            snap.ArchetypeBackups[i].RestoreTo();

        // Mappings from a pre-rollback replay must not resolve. Keep the map
        // array itself: ReplayCore re-initialises it before reading, so the
        // next replay reuses it instead of allocating.
        _replayMapCount = 0;

        CommandTimeline = nextTimeline;
        RecycleStateSnapshotPayload(snap);
    }

    internal void ReleaseStateSnapshot(WorldStateSnapshot snapshot)
    {
        if (!snapshot.TryGetLivePayload(out var snap) ||
            !ReferenceEquals(snap.SourceWorld, this))
        {
            return;
        }

        RecycleStateSnapshotPayload(snap);
    }

    private void RecycleStateSnapshotPayload(WorldStateSnapshotPayload snapshot)
    {
        snapshot.IsRecycled = true;
        snapshot.Clear();
        if (_disposed)
            snapshot.ReleaseStorage();
        else
            _stateSnapshotPool.Push(snapshot);
    }

    /// <summary>
    /// Computes the SHA-256 rollback/lockstep projection of live state: slot
    /// versions, then non-empty archetypes in physical row order (entity ids
    /// and component field values). It excludes chunk capacity, empty
    /// archetypes and the free list. Returns 32 raw bytes; use
    /// <c>Convert.ToHexString(world.Checksum())</c> for a hex string.
    /// </summary>
    public byte[] Checksum() => Core.WorldSnapshot.ComputeChecksum(this);

    /// <summary>
    /// Computes SHA-256 over the exact canonical version-5 snapshot payload,
    /// excluding its CRC32 trailer. It includes chunk capacity, slot versions,
    /// non-empty archetypes and their component schemas, and ordered
    /// free-list state; two worlds match exactly when their canonical persistence
    /// payloads match.
    /// </summary>
    public byte[] CanonicalChecksum() => Core.WorldSnapshot.ComputeCanonicalChecksum(this);

    // Load and Clone call this only on a newly constructed World. Reusing a World
    // would leave existing snapshots and caches pointing at discarded archetypes.
    internal void InitializeSnapshotSlots(int entitySlotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(entitySlotCount);
        if (_entitySlotCount != 0 || _archetypes.Count != 0 ||
            _queries.Count != 0 || _stateSnapshotPool.Count != 0)
            throw new InvalidOperationException("Snapshot slots require a fresh World.");

        EnsureEntityCapacity(entitySlotCount);
        _entitySlotCount = entitySlotCount;
        if (_freeIds.Length < entitySlotCount)
            Array.Resize(ref _freeIds, entitySlotCount);
    }

    internal ReadOnlySpan<int> FreeList => _freeIds.AsSpan(0, _freeIdCount);

    internal void SetSnapshotEntityVersion(int entityId, int version)
    {
        ValidateSnapshotEntitySlot(entityId);
        _records[entityId].Version = version;
    }

    internal int GetEntityVersion(int entityId)
    {
        ValidateSnapshotEntitySlot(entityId);
        return _records[entityId].Version;
    }

    internal void SetSnapshotLocation(Entity entity, Archetype archetype, int rowIndex)
    {
        ValidateSnapshotEntitySlot(entity.Id);
        _records[entity.Id].Archetype = archetype;
        _records[entity.Id].RowIndex = rowIndex;
    }

    internal void SetSnapshotFreeList(ReadOnlySpan<int> entityIds)
    {
        if (_freeIds.Length < entityIds.Length)
            Array.Resize(ref _freeIds, entityIds.Length);
        entityIds.CopyTo(_freeIds);
        _freeIdCount = entityIds.Length;
    }

    internal void CopyFreeIdsFrom(World source)
    {
        var count = source._freeIdCount;
        if (_freeIds.Length < count)
            Array.Resize(ref _freeIds, count);
        Array.Copy(source._freeIds, _freeIds, count);
        _freeIdCount = count;
    }

    internal void RecalculateReservedCount()
    {
        var occupiedCount = 0;
        for (var i = 0; i < _entitySlotCount; i++)
        {
            if (_records[i].IsOccupied)
                occupiedCount++;
        }

        _reservedCount = _entitySlotCount - _freeIdCount - occupiedCount;
    }

    [Conditional("DEBUG")]
    private void AssertNoReservedSlots()
    {
        var occupiedCount = 0;
        for (var i = 0; i < _entitySlotCount; i++)
        {
            if (_records[i].IsOccupied)
                occupiedCount++;
        }

        Debug.Assert(_entitySlotCount - _freeIdCount - occupiedCount == 0,
            "A captured world state must not contain reserved entity slots.");
    }

    private void ValidateSnapshotEntitySlot(int entityId)
    {
        if (entityId < 0 || entityId >= _entitySlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(entityId));
        }
    }

}

