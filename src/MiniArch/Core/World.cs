using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
/// <item><b>Id reservation</b> — recording a create on a <c>CommandStream</c>
/// reserves World ids on the calling thread. Record and submit every stream of
/// a World from that World's single writer thread.</item>
/// </list>
/// </remarks>
public sealed partial class World : IDisposable
{
    private const int DefaultInitialArchetypeCapacity = 128;
    internal const int MaxInitialArchetypeCapacity = 1 << 20;

    private readonly Dictionary<Signature, Archetype> _archetypes = new();
    // Secondary index of every archetype whose ComponentMask is canonical (all
    // component ids < 512, so PopCount(mask) == component count and the mask is
    // a unique key), filled when the archetype is created; mask lookups resolve
    // without allocating a Signature. A non-canonical mask is not a unique key,
    // so those archetypes are only in _archetypes (plus the lazily filled
    // _archetypeByHash lookup cache); component ids stay unbounded.
    private readonly Dictionary<ComponentMask, Archetype> _archetypeByMask = new();

    // Hash-keyed cache for non-canonical masks (component ids >= 512).
    // Avoids allocating a Signature object on repeated lookup. Each bucket
    // holds archetypes whose normalized component set produced the same hash;
    // collisions are rare but handled via full SequenceEqual.
    private readonly Dictionary<int, List<Archetype>> _archetypeByHash = new();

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
    /// Incremented whenever a reservation is released (<see cref="TryReleaseReserved"/>,
    /// which <see cref="ReleaseReservedEntity"/> also goes through). Used by
    /// <see cref="CommandStream"/> as an epoch guard to avoid scanning pending
    /// batches on the normal Submit path.
    /// </summary>
    internal int ReservedReleaseEpoch;

    // Not part of a snapshot: a restored allocator may reuse the same
    // (id, version), but commands recorded on the old timeline must not.
    internal ulong CommandTimeline = 1;

    internal int _reservedCount;

    // Placeholder -> local real entity mapping for FrameDelta replay.
    // Indexed by placeholder seq (Entity.Version when Id == -1).
    // Reused across ReplayCore calls; never allocated per call in steady state.
    // mapLen resets to 0 at the start of each ReplayCore call to prevent stale
    // mappings from previous frames leaking into the current replay.
    private Entity[] _replayPlaceholderMap = [];
    // Valid prefix length of _replayPlaceholderMap: published by ReplayCore,
    // read by TryResolvePlaceholder, reset to 0 by RestoreState and Dispose.
    private int _replayMapCount;

    /// <summary>The last successful replay's seq -> real map (sentinel = unmapped).</summary>
    internal ReadOnlySpan<Entity> ReplayPlaceholderMap => new(_replayPlaceholderMap, 0, _replayMapCount);
    // Archetypes of recent replayed Creates, scanned in slot order and
    // replaced round-robin; see ReplayCreateOpCore.
    private const int ReplayCreateCacheSize = 4;
    private readonly Archetype?[] _replayCreateArchetypes = new Archetype?[ReplayCreateCacheSize];
    private int _nextReplayCreateSlot;

    private EntityRecord[] _records;
    private int _entitySlotCount;
    private Dictionary<QueryDescription, MiniArch.Core.QueryCache> _queries = new();
    private Archetype[] _archetypeSnapshot = Array.Empty<Archetype>();
    private readonly int _initialArchetypeCapacity;
    private int[] _freeIds;
    private int _freeIdCount;
    // Within a Replay or Submit alignment only, _freeIdCount includes
    // tombstones. Outside those operations the stack is always packed.
    private int _firstFreeHole = int.MaxValue;
    private int _freeHoles;

    private readonly List<Entity> _destroyOrderScratch;
    private int[] _destroyVisitedGen = [];
    private int _destroyCurrentGen;
    // DestroyEachIfAlive: entities moved into a hole and the row each held first.
    private Entity[] _destroyMovedEntities = [];
    private int[] _destroyMovedFromRows = [];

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
    /// <param name="initialArchetypeCapacity">
    /// Rows each new archetype allocates up front, capped at one segment; storage
    /// doubles from there. Segment (chunk) size comes from component sizes only.
    /// The value is stored by <see cref="WorldSnapshot.Save"/> and covered by
    /// <see cref="CanonicalChecksum"/>.
    /// </param>
    /// <param name="entityCapacity">Entity slots allocated up front.</param>
    public World(int initialArchetypeCapacity = DefaultInitialArchetypeCapacity, int entityCapacity = 64)
    {
        if (initialArchetypeCapacity <= 0 || initialArchetypeCapacity > MaxInitialArchetypeCapacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialArchetypeCapacity),
                $"Initial archetype capacity must be in the range [1, {MaxInitialArchetypeCapacity}].");
        }

        if (entityCapacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entityCapacity), "Entity capacity must be non-negative.");
        }

        _initialArchetypeCapacity = initialArchetypeCapacity;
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
        _destroyMovedEntities = [];
        _destroyMovedFromRows = [];
        _replayPlaceholderMap = [];
        _replayMapCount = 0;
        Array.Clear(_replayCreateArchetypes);
        _stateSnapshotPool.Clear();
        ClearCreateArchetypeCache();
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
            "Query iteration and structural changes (Create/Destroy/Add/Remove) " +
            "must not overlap in the same thread. Snapshot the query before parallel work.");
#endif
    }

    /// <summary>
    /// Gets the entity metadata capacity.
    /// </summary>
    public int EntityCapacity => _records.Length;

    /// <summary>
    /// Number of alive entities. Ids reserved by a <c>CommandStream</c> that has
    /// not been submitted are not counted. O(1) and allocation-free.
    /// </summary>
    public int EntityCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _entitySlotCount - (_freeIdCount - _freeHoles) - _reservedCount;
        }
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

    internal int InitialArchetypeCapacity => _initialArchetypeCapacity;

    internal int EntitySlotCount => _entitySlotCount;

    internal int ReservedCount => _reservedCount;

    internal ReadOnlySpan<EntityRecord> EntityRecords => _records.AsSpan(0, _entitySlotCount);

    internal Archetype[] Archetypes => Volatile.Read(ref _archetypeSnapshot);

    internal int ArchetypeCount => Volatile.Read(ref _archetypeSnapshot).Length;

    /// <summary>
    /// Creates a <see cref="ChangeWatch{TComponent, TValue, THandler}"/> that tracks
    /// projected value changes for component type <typeparamref name="TComponent"/>.
    /// The watch is not bound to this world; it scans the world passed to each call.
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

        if (filter.GetRequiredTypes().IsEmpty && filter.GetExcludedTypes().IsEmpty && filter.GetAnyTypes().IsEmpty)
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
        return TryGetLocation(entity, out var record)
            && record.Archetype!.TryGetComponentIndex(Component<T>.ComponentType, out _);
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
        var record = RequireLocation(entity);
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
        var record = RequireLocation(entity);
        var arch = record.Archetype!;
        if (!arch.TryGetComponentIndex(GetComponentType<T>(), out var componentIndex))
            ThrowComponentNotFound<T>(entity);
        return ref arch.GetComponentRefAt<T>(componentIndex, record.RowIndex);
    }

    /// <summary>
    /// Creates a cached <see cref="EntityAccessor"/> for multiple component
    /// reads/writes on the same entity. The entity's (archetype,row) lookup
    /// is performed once; subsequent <see cref="EntityAccessor.Get{T}"/> (a writable
    /// reference) and <see cref="EntityAccessor.Has{T}"/> calls on the returned
    /// accessor skip the entity lookup entirely.
    /// </summary>
    /// <remarks>
    /// The returned accessor is an unchecked borrow. Discard it and any refs obtained
    /// from it before Create/Destroy/Add/Remove/RestoreState or any other
    /// entity-storage structural change.
    /// </remarks>
    public EntityAccessor Access(Entity entity)
    {
        AssertNotDisposed();
        var info = RequireLocation(entity);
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
        archetype.CopyRow(sourceInfo.RowIndex, destRow);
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

        archetype = new Archetype(signature, ResolveComponentTypes(signature), _initialArchetypeCapacity);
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

    internal void ReplayCore(FrameDelta delta)
    {
        // Even a rejected delta keeps the mutations of its applied prefix.
        try
        {
            ReplayOperations(delta);
        }
        finally
        {
            CompactFreeIds();
        }
    }

    private unsafe void ReplayOperations(FrameDelta delta)
    {
        AssertNotDisposed();

        // The map array lives in _replayPlaceholderMap (only Reserve grows it);
        // mapLen is its valid prefix for this replay, published at the end.
        var mapLen = 0;

        // Pin the backing buffer once for the entire replay: component data is
        // copied straight from it.
        fixed (byte* bufPtr = delta._buffer)
        {
            // Keep this loop small: Set (the bulk of a steady-state frame) is
            // inline, the rest calls out of line with plain arguments. Inlining
            // everything, or passing this decoder by ref, spills the loop's
            // state to the stack on every op.
            var decoder = delta.GetDecoder();
            Archetype? setArch = null;
            var setComp = default(ComponentType);
            var setCol = -1;
            var setSize = 0;
            var setHasRefs = false;
            // Base of the cached column when its archetype is flat. Valid only
            // until a non-Set op, which may reallocate archetype storage; those
            // ops clear setArch, so a cache hit implies the base is current.
            ref byte setBase = ref Unsafe.NullRef<byte>();
            var setFlat = false;
            while (decoder.MoveNext())
            {
                var kind = decoder.Kind;
                var entity = decoder.Entity;
                // Every kind but Reserve targets a mapped entity; it is resolved
                // before the payload is read.
                if (entity.Id < 0 && kind != DeltaOpKind.Reserve)
                    entity = ResolveReplayEntity(entity, _replayPlaceholderMap, mapLen);

                if (kind == DeltaOpKind.Set)
                {
                    var comp = decoder.ReadComponentType();
                    var dataSize = decoder.ReadVarint();
                    var dataOffset = decoder.CurrentPosition;
                    _ = decoder.ReadBytes(dataSize);

                    // Write in place. Runs of Sets share an archetype and type, so
                    // the column lookup and the Entity-field check are reused
                    // until either changes; archetype column maps never change.
                    var loc = RequireLocation(entity);
                    var arch = loc.Archetype!;
                    if (arch != setArch || comp != setComp)
                    {
                        if (!arch.TryGetComponentIndex(comp, out setCol))
                            ThrowReplaySetMissingComponent(entity, comp);
                        setArch = arch;
                        setComp = comp;
                        setSize = arch._elementSizes[setCol];
                        setHasRefs = !EntityFieldResolver.GetOffsets(comp).IsEmpty;
                        setFlat = !arch.IsChunked;
                        if (setFlat)
                            setBase = ref arch.GetFlatColumnBase(setCol);
                    }
                    if (setSize > decoder.End - dataOffset)
                        ThrowReplayDataPastEnd(comp, setSize, decoder.End - dataOffset);
                    if (setFlat)
                        Archetype.CopySmall(ref Unsafe.Add(ref setBase, loc.RowIndex * setSize),
                            ref *(bufPtr + dataOffset), setSize);
                    else
                        arch.WriteComponentRaw(setCol, loc.RowIndex, bufPtr + dataOffset);
                    if (setHasRefs)
                        ResolveReplayCell(loc, comp, new ReadOnlySpan<Entity>(_replayPlaceholderMap, 0, mapLen));
                    continue;
                }

                setArch = null; // non-Set ops may reallocate archetype storage

                if (kind == DeltaOpKind.Add)
                {
                    var comp = decoder.ReadComponentType();
                    var dataSize = decoder.ReadVarint();
                    var dataOffset = decoder.CurrentPosition;
                    _ = decoder.ReadBytes(dataSize);

                    ApplyRawAdd(entity, RequireLocation(entity), comp, bufPtr + dataOffset, decoder.End - dataOffset);
                    if (!EntityFieldResolver.GetOffsets(comp).IsEmpty)
                    {
                        // Add moved the entity; read its new location.
                        ResolveReplayCell(RequireLocation(entity), comp,
                            new ReadOnlySpan<Entity>(_replayPlaceholderMap, 0, mapLen));
                    }
                    continue;
                }

                if (kind == DeltaOpKind.Create)
                {
                    // The out-of-line Create reads its payload from a copy.
                    var payload = decoder;
                    ReplayCreateOpResolved(entity, ref payload, bufPtr,
                        new ReadOnlySpan<Entity>(_replayPlaceholderMap, 0, mapLen));
                    decoder = payload;
                    continue;
                }

                var removed = kind == DeltaOpKind.Remove ? decoder.ReadComponentType() : default;
                mapLen = ReplayEntityOp(kind, entity, removed, mapLen);
            }
        }

        _replayMapCount = mapLen;
    }

    /// <summary>
    /// Applies a Reserve, Release, Remove or Destroy op of <see cref="ReplayCore"/>
    /// and returns the placeholder map's new valid length.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReplayEntityOp(DeltaOpKind kind, Entity entity, ComponentType component, int mapLen)
    {
        switch (kind)
        {
            case DeltaOpKind.Reserve:
                if (entity.IsPlaceholder)
                {
                    // Placeholder: allocate a fresh local id.
                    // A mixed wire stream may pop through earlier real-id removals.
                    while (_freeIdCount > 0 && _freeIds[_freeIdCount - 1] < 0)
                    {
                        _freeIdCount--;
                        _freeHoles--;
                    }
                    var real = ReserveEntity();
                    EnsurePlaceholderMap(ref _replayPlaceholderMap, ref mapLen, entity.Version);
                    _replayPlaceholderMap[entity.Version] = real;
                }
                else
                {
                    EnsureReplayReservation(entity);
                }
                return mapLen;

            case DeltaOpKind.Release:
                ReleaseReservedEntity(entity);
                return mapLen;

            case DeltaOpKind.Remove:
                RemoveComponent(entity, component);
                return mapLen;

            case DeltaOpKind.Destroy:
                DestroyIfAlive(entity);
                return mapLen;

            default:
                throw new InvalidOperationException(
                    $"Unknown FrameDelta operation kind: 0x{(byte)kind:X2}");
        }
    }

    // ── Replay placeholder helpers ─────────────────────────────────────

    /// <summary>
    /// Resolves the placeholder Entity fields of one component cell after its
    /// bytes were copied from the delta. The delta buffer is shared by every
    /// world that replays it, so references are resolved in this world's own
    /// cell, never in the delta.
    /// </summary>
    private static void ResolveReplayCell(
        EntityRecord location, ComponentType componentType, ReadOnlySpan<Entity> placeholderMap)
    {
        var archetype = location.Archetype!;
        EntityFieldResolver.ResolveInPlace(
            archetype.GetWritableComponentBytes(
                archetype.GetComponentIndexFast(componentType), location.RowIndex),
            componentType, placeholderMap);
    }

    private static void EnsurePlaceholderMap(ref Entity[] map, ref int mapLen, int seq)
    {
        if (seq < mapLen) return;
        // The map is reused across replays and keeps its peak length; only the
        // prefix this replay reaches is reset, so a past spawn wave does not
        // cost every later replay. Lookups are bounded by mapLen.
        ArrayGrowth.EnsureLength(ref map, seq + 1, 64);
        map.AsSpan(mapLen, seq + 1 - mapLen).Fill(new Entity(-1, -1)); // IsUnmappedSentinel: not yet mapped
        mapLen = seq + 1;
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

        // Two 32-entry spans of 4-byte elements cost 2 x 128 bytes of stack.
        // Entities with more components spill to ArrayPool, which is amortized
        // zero-allocation.
        const int MaxStackComponents = 32;

        if (compCount <= MaxStackComponents)
        {
            Span<ComponentType> types = stackalloc ComponentType[compCount];
            Span<int> offsets = stackalloc int[compCount];
            ReplayCreateOpCore(ref decoder, bufPtr, entity, types, offsets, placeholderMap);
        }
        else
        {
            var poolTypes = ArrayPool<ComponentType>.Shared.Rent(compCount);
            var poolOffsets = ArrayPool<int>.Shared.Rent(compCount);
            try
            {
                ReplayCreateOpCore(
                    ref decoder, bufPtr, entity,
                    poolTypes.AsSpan(0, compCount), poolOffsets.AsSpan(0, compCount), placeholderMap);
            }
            finally
            {
                ArrayPool<ComponentType>.Shared.Return(poolTypes);
                ArrayPool<int>.Shared.Return(poolOffsets);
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
        Entity entity, scoped Span<ComponentType> types, scoped Span<int> offsets,
        scoped ReadOnlySpan<Entity> placeholderMap)
    {
        // One pass over the Create payload records each type and data offset;
        // data is written below once the archetype (and so the row) is known.
        // The declared sizes are not kept: the archetype's element size is what
        // gets copied, bounded by the end of the delta (Validate checks that the
        // two agree).
        decoder.ReadCreateComponents(types, offsets);

        // A spawn wave repeats a few component lists. EmitCreate writes the list
        // in ascending type order, which is the archetype's signature, so a list
        // equal to a recent Create's signature reuses that archetype with
        // column i = entry i. Other lists (unsorted or duplicated, from old or
        // malformed deltas) never match and take the mask lookup. Archetypes
        // live until Dispose, so cached ones stay valid.
        var archetype = FindReplayCreateArchetype(types);
        var inSignatureOrder = archetype is not null;
        archetype ??= LookUpReplayCreateArchetype(types);

        // Copy each component into its column, then resolve its Entity fields
        // in the cell (the delta buffer is shared and must not be mutated).
        var rowIndex = PlaceEntityInArchetype(entity, archetype);
        var end = decoder.End;
        for (var i = 0; i < types.Length; i++)
        {
            var colIdx = inSignatureOrder ? i : archetype.GetComponentIndexFast(types[i]);
            var size = archetype._elementSizes[colIdx];
            if (size > end - offsets[i])
                ThrowReplayDataPastEnd(types[i], size, end - offsets[i]);
            archetype.WriteComponentRaw(colIdx, rowIndex, bufPtr + offsets[i]);
            if (!EntityFieldResolver.GetOffsets(types[i]).IsEmpty)
            {
                EntityFieldResolver.ResolveInPlace(
                    archetype.GetWritableComponentBytes(colIdx, rowIndex), types[i], placeholderMap);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Archetype? FindReplayCreateArchetype(ReadOnlySpan<ComponentType> types)
    {
        foreach (var archetype in _replayCreateArchetypes)
        {
            if (archetype is not null && SignatureIs(archetype.Signature.AsSpan(), types))
                return archetype;
        }
        return null;
    }

    private static bool SignatureIs(ReadOnlySpan<ComponentType> signature, ReadOnlySpan<ComponentType> types)
    {
        if (signature.Length != types.Length)
            return false;
        for (var i = 0; i < types.Length; i++)
        {
            if (signature[i].Value != types[i].Value)
                return false;
        }
        return true;
    }

    // Out of line: inlining the mask lookup would crowd the column writes of
    // ReplayCreateOpCore out of its inline budget.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Archetype LookUpReplayCreateArchetype(ReadOnlySpan<ComponentType> types)
    {
        var builder = new MaskBuilder();
        foreach (var type in types)
            builder.SetBit(type.Value);
        var archetype = GetOrCreateArchetype(builder.ToMask(), types);
        _replayCreateArchetypes[_nextReplayCreateSlot] = archetype;
        _nextReplayCreateSlot = (_nextReplayCreateSlot + 1) % ReplayCreateCacheSize;
        return archetype;
    }

    /// <summary>
    /// Adds a reserved entity to an archetype and records its location; the
    /// caller writes the component values (CommandStream materialization,
    /// Replay creates, <see cref="MaterializeEmptyReservedEntity"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PlaceEntityInArchetype(Entity entity, Archetype archetype)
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
    /// must already have been reserved via <see cref="ReserveEntity"/>
    /// or a Replay Reserve op —this method does not re-check reservation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MaterializeEmptyReservedEntity(Entity entity)
    {
        PlaceEntityInArchetype(entity, GetEmptyArchetype());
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
    /// GC memory. Suitable for GGPO-style 60fps frame save/restore cycles,
    /// including rollback windows deeper than 1 frame. Cost grows with entity
    /// slots plus live component rows; there is no fixed entity cap.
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

        // The slot table and free-id buffer only grow while the world is
        // alive, so both still hold everything this world captured.
        Array.Copy(snap.Records, _records, snap.EntitySlotCount);
        _entitySlotCount = snap.EntitySlotCount;
        Array.Copy(snap.FreeIds, _freeIds, snap.FreeIdCount);
        _freeIdCount = snap.FreeIdCount;

        // CaptureState rejects outstanding reservations, so the restored slot
        // table has none; no need to rescan it.
        _reservedCount = 0;
        Debug.Assert(CountReservedSlots() == 0, "A captured world state must not contain reserved entity slots.");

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
        snapshot.EndLease();
        if (_disposed)
            snapshot.ReleaseStorage();
        else
            _stateSnapshotPool.Push(snapshot);
    }

    /// <summary>
    /// Computes the SHA-256 rollback/lockstep projection of live state: slot
    /// versions, then non-empty archetypes in physical row order (entity ids
    /// and component field values). It excludes initial archetype capacity, empty
    /// archetypes and the free list. Returns 32 raw bytes; use
    /// <c>Convert.ToHexString(world.Checksum())</c> for a hex string.
    /// </summary>
    public byte[] Checksum() => Core.WorldSnapshot.ComputeChecksum(this);

    /// <summary>
    /// Computes SHA-256 over the exact canonical version-5 snapshot payload,
    /// excluding its CRC32 trailer. It includes initial archetype capacity, slot versions,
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
        for (var i = 0; i < entityIds.Length; i++)
            _records[entityIds[i]].RowIndex = i;
    }

    internal void RecalculateReservedCount() => _reservedCount = CountReservedSlots();

    // Every slot is occupied, free or reserved.
    private int CountReservedSlots()
    {
        var occupiedCount = 0;
        for (var i = 0; i < _entitySlotCount; i++)
        {
            if (_records[i].IsOccupied)
                occupiedCount++;
        }

        return _entitySlotCount - _freeIdCount - occupiedCount;
    }

    private void ValidateSnapshotEntitySlot(int entityId)
    {
        if (entityId < 0 || entityId >= _entitySlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(entityId));
        }
    }

}

