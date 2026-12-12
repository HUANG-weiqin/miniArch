# MiniArch API Reference

---

## World

[`MiniArch`] Primary entry point. Manages entities and components.

| Method | Description |
|---|---|
| `new World(int initialArchetypeCapacity = 128, int entityCapacity = 64)` | Create a world. `initialArchetypeCapacity` (1 to 2^20) is the rows each new archetype allocates up front, capped at one segment; segment (chunk) size comes from component sizes. It is stored in the v5 snapshot header and covered by `CanonicalChecksum()`. `entityCapacity` is the number of entity slots allocated up front |
| `CreateEmpty()` | Create entity with no components |
| `Create<T1..T16>(...)` | Create entity with 1–16 components |
| `Destroy(Entity)` | Remove only the specified entity |
| `Destroy(ReadOnlySpan<Entity>)` | Remove the specified entities in a batch |
| `Destroy(in QueryDescription)` | Destroy every entity in the matching archetypes, resetting each archetype in one step |
| `IsAlive(Entity)` | Validate entity handle |
| `EnsureCapacity(int)` | Pre-allocate entity slots |
| `Add<T>(Entity, T)` | Add a component |
| `Set<T>(Entity, T)` | Set a component value (throws if missing) |
| `Remove<T>(Entity)` | Remove a component |
| `Get<T>(Entity)` | Get component by value |
| `GetRef<T>(Entity)` | Get component by ref (zero-copy in-place mutation) |
| `TryGet<T>(Entity, out T)` | Try-get a component |
| `Has<T>(Entity)` | Check component existence |
| `GetSingleton<T>()` | Get single entity with component (throws if zero or >1) |
| `Access(Entity)` | Returns `EntityAccessor` for batched operations |
| `Query(in QueryDescription)` | Create a query |
| `Clone(Entity)` | Copy only the specified entity's components into a new entity |
| `Clone()` | Materialize a new independent world (branching / checkpoint) |
| `Watch<TComponent,TValue,THandler>(QueryDescription?)` | Create a value-change watch over the `TValue` that `THandler` projects from `TComponent` (use `TValue = TComponent` with an identity `Project` to watch the whole component); returns `ChangeWatch<TComponent, TValue, THandler>` |
| `Watch<THandler>(QueryDescription)` | Create a structural-transition watch; returns `TransitionWatch<THandler>` |
| `CaptureState()` | Save mutable state into an opaque handle for in-place rollback |
| `RestoreState(WorldStateSnapshot)` | Revert world to a previously captured state |
| `EntityCount` | Property: number of alive entities (O(1)) |
| `EntityCapacity` | Property: number of entity slots allocated (grows by doubling; `EnsureCapacity` pre-sizes it) |
| `Checksum()` | SHA-256 rollback/lockstep projection: slot versions, then non-empty archetypes in physical row order (entity ids and field values); excludes the initial archetype capacity, empty archetypes and the free list |
| `CanonicalChecksum()` | SHA-256 over the exact v5 `WorldSnapshot.Save` payload without its CRC trailer: initial archetype capacity, slot versions, non-empty archetypes and their schemas, ordered free list |
| `GetArchetypeStats()` | Returns per-archetype statistics |
| `Dispose()` | Release resources |

---

## Entity

[`MiniArch`] Entity handle.

```csharp
public readonly record struct Entity(int Id, int Version)
```

- `Id` — unique entity ID within the world
- `Version` — incremented on destroy/recycle for stale handle detection
- `IsValid` — `true` when `Id >= 0 && Version > 0`

`default(Entity)` is invalid; real entities start at `Version = 1`.

---

## QueryDescription

[`MiniArch`] Describes which entities a query matches.

| Method | Description |
|---|---|
| `With<T>()` | Include required component |
| `Without<T>()` | Exclude entities with this component |
| `WithAny<T>()` | OR-match: include entities that have this component |
| `Exact()` | Match only archetypes whose component set is exactly the required set |

---

## Query

[`MiniArch`] An enumerable result set from `World.Query()`.

| Member | Description |
|---|---|
| `GetEnumerator()` | `foreach` support over matching entities |
| `GetChunks()` | Returns `ReadOnlySpan<ChunkView>` for chunk-level iteration |
| `ForEachChunk(ChunkAction)` | Sequential chunk iteration |
| `ForEachChunk<TForEach>(ref TForEach)` | Struct-generic sequential iteration (zero-alloc, JIT-devirtualised) |
| `ForEachChunkParallel(ChunkAction)` | Multi-threaded chunk iteration |
| `ForEachChunkParallel<TForEach>(TForEach)` | Multi-threaded via struct job |
| `OrderByEntityId()` | Sorted ascending by entity ID |
| `OrderByEntityIdDescending()` | Sorted descending by entity ID |
| `OrderByComponent<T>(Comparison<T>)` | Sorted by component value, equal values by entity ID; reverse the comparison for descending order |

> **See also:** [IChunkForEach](#ichunkforeach-zero-alloc-chunk-iteration) for the struct-generic pattern.

---

## ChunkView

[`MiniArch`] A contiguous slice of entities and their component arrays.

```csharp
public int Count { get; }
public ReadOnlySpan<Entity> GetEntities()
public Span<T> GetSpan<T>() where T : unmanaged
public bool TryGetSpan<T>(out Span<T> span) where T : unmanaged
```

`GetSpan<T>` requires the chunk's archetype to contain `T`: Debug builds assert it,
Release builds leave it unchecked and fail with `IndexOutOfRangeException`. Use
`TryGetSpan<T>` for a component that only some matched archetypes have.

---

## ChangeWatch\<TComponent, TValue, THandler\>

[`MiniArch`] A pull-based watch that tracks value changes — the handler both projects component data into a tracked value and receives change callbacks. To watch the whole component, use `TValue = TComponent` and return the component from `Project`. Obtained via `World.Watch<TComponent, TValue, THandler>()`.

```csharp
public sealed class ChangeWatch<TComponent, TValue, THandler>
    where TComponent : unmanaged
    where TValue : unmanaged, IEquatable<TValue>
    where THandler : struct, IChangeHandler<TComponent, TValue>
{
    public ref THandler Handler { get; }
    public void Snapshot(World world);
    public void Diff(World world);
}
```

| Member | Description |
|---|---|
| `Handler` | Gets/sets the handler struct. Mutations affect subsequent `Diff` calls. |
| `Snapshot(World)` | Records a baseline of all matching entities' projected values. Must be called before `Diff`. |
| `Diff(World)` | Scans the world; for each entity whose projected value differs from baseline, collects the diff into an internal buffer, then dispatches `IChangeHandler.OnChange` callbacks (two-phase safety). |

A baseline belongs to the full `(Entity.Id, Entity.Version)` identity. An entity without one (new, or a replacement that reuses an id) is compared against `default` and reported only when its projected value differs from `default`.

---

## TransitionWatch\<THandler\>

[`MiniArch`] A pull-based watch that tracks structural transitions (entities entering/exiting a query filter). Obtained via `World.Watch<THandler>(QueryDescription)`.

```csharp
public sealed class TransitionWatch<THandler>
    where THandler : struct, ITransitionHandler
{
    public ref THandler Handler { get; }
    public void Snapshot(World world);
    public void Diff(World world);
}
```

| Member | Description |
|---|---|
| `Handler` | Gets/sets the handler struct. |
| `Snapshot(World)` | Records which entities currently match the filter. |
| `Diff(World)` | Compares current entities against snapshot; dispatches `ITransitionHandler.OnChange` for each entity that entered or exited. |

Membership uses the full `(Entity.Id, Entity.Version)` identity. Reusing an id reports an exit for the old generation and an entry for the new one.

---

## IChangeHandler\<TComponent, TValue\>

[`MiniArch`] Handler interface for `ChangeWatch<TComponent, TValue, THandler>`.

```csharp
public interface IChangeHandler<TComponent, TValue>
    where TComponent : unmanaged
    where TValue : unmanaged, IEquatable<TValue>
{
    TValue Project(in TComponent component);
    void OnChange(World world, Entity entity, in TValue oldValue, in TValue newValue);
}
```

- `Project` — transforms a component into the tracked value (e.g. extract a single field, or return the component itself)
- `OnChange` — called during `Diff` for each entity whose projected value changed

---

## ITransitionHandler

[`MiniArch`] Handler interface for `TransitionWatch<THandler>`.

```csharp
public interface ITransitionHandler
{
    void OnChange(World world, Entity entity, TransitionKind kind);
}
```

Where `TransitionKind` is:

```csharp
public enum TransitionKind { Entered, Exited }
```

---

## Snapshot/Diff Pull-Event Semantics

All Watch types follow the same pull-event model:

1. **Snapshot** records a baseline of the current world state for the tracked component or query filter.
2. **Diff** rescans the world, compares against the baseline, and dispatches callbacks for changes.

Key properties:

| Property | Description |
|---|---|
| **No per-write cost** | Watch types do not intercept `Set`/`Add`/`Remove`. Zero cost when not used. |
| **Two-phase callback safety** | `Diff` collects all changes into a buffer before dispatching any callbacks. A handler that mutates the world during `OnChange` (e.g. spawning a health bar entity) does not corrupt the diff iteration. |
| **Stale slot semantics** | An entity without a `Snapshot` baseline is compared against `default`: it is reported (old value `default`) only when its current value differs from `default`. Entities removed/destroyed after `Snapshot` are not reported (the current scan cannot find them). |
| **No automatic baseline advance** | Multiple `Diff` calls against the same `Snapshot` repeat the same callbacks. Call `Snapshot` again to advance the baseline. |
| **Handler mutation via `ref`** | Access `ref watch.Handler` to mutate the handler struct between `Snapshot`/`Diff` calls (e.g. toggle an accumulation flag). |
| **Allocation** | Internal arrays grow as needed; after warm-up, steady-state `Snapshot`+`Diff` cycles allocate zero heap memory (no per-call GC allocations). |
| **Dense version membership** | Baselines and `TransitionWatch` membership use a dense version array indexed by `Entity.Id` (0 = absent) for O(1) checks; the member list resets it at the next `Snapshot`/`Diff`. |
| **Not bound to a world** | A watch scans whichever `World` is passed to `Snapshot`/`Diff`; entities are matched by `(Entity.Id, Entity.Version)`. |
| **Filter flexibility** | `ChangeWatch` accepts an optional `QueryDescription` for multi-component filtering. `TransitionWatch` requires a non-empty `QueryDescription` filter (throws `ArgumentException` for empty). |

---

## CommandStream

[`MiniArch.Core`] Single-threaded deferred mutation recorder. Component mutations are
appended to typed stores and consumed as one deterministic batch.

| Member | Description |
|---|---|
| `Create()` | Record entity creation |
| `Track(Entity)` | Returns `EntitySlot` that resolves placeholder→real on Submit, or on `Replay(ownDelta, resolveSlots: true)` after `Snapshot()` + `Clear()` |
| `Add<T>(Entity, T)` | Record component addition; existing-entity liveness is decided when the stream is consumed |
| `Set<T>(Entity, T)` | Record component value change; existing-entity liveness is decided when the stream is consumed |
| `Remove<T>(Entity)` | Record component removal; existing-entity liveness is decided when the stream is consumed |
| `Destroy(Entity)` | Record entity destruction |
| `Clone(Entity)` | Record a single-entity component copy |
| `Validate()` | Check placeholder/layout and component-presence contracts without mutating the `World` |
| `Submit()` | Apply recorded changes synchronously; apply-time contract failures may leave earlier commands applied |
| `Snapshot()` | Produce a budget-valid `FrameDelta` without applying; semantic validation is opt-in |
| `SnapshotInto(FrameDelta)` | Produce into a reusable target; an over-budget frame leaves the target empty, every other rejection leaves it unchanged |
| `Replay(FrameDelta, Boolean)` | Apply a delta to produce identical state; `true` resolves the `EntitySlot`s this stream tracked in the frame its last `Snapshot()` + `Clear()` produced. Pass `true` only for that own delta: placeholder numbers restart at 0 on every stream, so on a peer's delta it binds your slots to the peer's entities |
| `Clear()` | Discard recorded commands without applying |
| `new CommandStream(World, Boolean deferredEntities = false)` | Bind a stream to a world; `deferredEntities: true` fixes it to placeholder entity IDs for lockstep mode |

**Rollback contract.** `CaptureState()` rejects outstanding real-id reservations, not every
recorded frame. A successful `RestoreState()` invalidates any still-recorded frame from the old
timeline; consumption and further reservation/Clone/pending cancellation reject it until
`Clear()` discards it. The same stream can then record a new frame. See [Rollback contract](#contract-commandstream-frames-across-capturestate-and-restorestate).

**Authority + mirrors.** A host that applies a frame and forwards it to mirror worlds records on
a real-id stream (`new CommandStream(world)`), calls `SnapshotInto(delta)` (or `Snapshot()`) and
then `Submit()`; each mirror that started from the same empty World replays the delta. The
producer never replays its own real-id delta: it still holds those reservations, and `Replay`
rejects it. A `deferredEntities: true` stream produces only placeholder deltas.

`Submit`, `Snapshot`, and `SnapshotInto` do **not** implicitly run
component-presence validation. Call `Validate()` explicitly before
consuming when fail-before-mutation semantics are required for that contract.
`Validate()` does not cover pending-slot invariants or FrameDelta budgets; those remain
consume-time checks. Failed Submit calls still discard the frame and can release real-id
reservations made during recording; this is not a promise of allocator rollback. The resulting typed apply and wire emit
share the same prepared Create → Component Ops → Destroy ordering. Mandatory
explicit/embedded Entity-reference and layout guards still run before
deferred-id resolution. These checks do not make Submit transactional:
without explicit presence validation, later apply-time failures may leave earlier commands
applied.

`Snapshot` and `SnapshotInto` reject a frame that exceeds `FrameDelta.MaxFrameBytes` or
`FrameDelta.MaxOpsPerFrame` while emitting it: each FrameDelta write checks the whole operation
before writing. No Snapshot rejection mutates the World. `SnapshotInto` leaves its target
**empty** after an over-budget rejection and **unchanged** after every other rejection.

### Embedded Entity component contract

Unmanaged components may contain `Entity` references at arbitrary depth through sequential or explicit structs, record private backing fields, generic wrappers, and `InlineArray` elements. Nested structs are not intrinsically invalid. Submit, Snapshot, `FrameDelta.Validate()`, Replay, and Clone use the same complete cached offset set; source and replay must therefore share the same offset discovery contract or they can diverge.

Entity-bearing `LayoutKind.Auto` graphs remain unsupported and fail fast. Exact overlapping explicit Entity ranges are deduplicated; partially overlapping Entity ranges are rejected rather than resolved ambiguously.

---

## EntitySlot

[`MiniArch.Core`] A tracked entity handle that auto-updates when a deferred placeholder is resolved.

```csharp
public readonly struct EntitySlot
{
    public Entity Value { get; }
    public static implicit operator Entity(EntitySlot slot) => slot.Value;
}
```

Obtained via `CommandStream.Track(Entity)`. Before resolution, `Value` returns the placeholder.
`Submit` resolves it to the real entity. `Replay` resolves it only when called as
`Replay(delta, resolveSlots: true)` on the same stream with that stream's own delta (the one
its last `Snapshot()` + `Clear()` produced); `Replay` with the default `resolveSlots: false`
leaves it a placeholder. Never pass `true` for a peer's delta: every stream numbers its
placeholders from 0, so the slots would bind to the peer's entities and lose their registration.

Each tracked placeholder owns a slot registration. `EntitySlot` is an external handle;
it cannot be stored as an ECS component.

---

## FrameDelta

[`MiniArch.Core`] Self-contained delta of world mutations.

| Member | Description |
|---|---|
| `MaxFrameBytes` | Maximum produced or accepted wire size (16 MiB) |
| `MaxOpsPerFrame` | Maximum produced or accepted operation count (1,000,000) |
| `OperationCount` | Total number of operations (bounded by `MaxOpsPerFrame`) |
| `IsEmpty` | Whether the delta has no entries |
| `AsSpan()` | Expose the packed wire bytes without copying |
| `Deserialize(ReadOnlySpan<byte>)` | Validate and copy wire bytes into a reusable delta |
| `Validate()` | Validate an untrusted delta's internal state machine and payloads |

---

## Rollback (CaptureState / RestoreState)

[`MiniArch`] In-place world rollback with zero-alloc steady-state.

```csharp
var snapshot = world.CaptureState();  // save current state
// ... mutate world ...
world.RestoreState(snapshot);         // revert, payload returned to pool
```

- **Zero-allocation** after warm-up (generation-stamped value leases over pooled payloads)
- **Create caches survive a restore** — archetypes created after the capture are still in the
  world, so re-creating the same component combinations after `RestoreState` stays
  allocation-free in steady state. The internal whole-world reset path still invalidates
  the cache, because it drops the archetypes themselves.
- **`CanonicalChecksum()` after `RestoreState()` matches a world that was never rolled back**,
  because the canonical payload ignores the empty archetypes the restore leaves behind.
- **Multiple snapshots** may be live simultaneously (GGPO-style multi-frame rollback window)
- **`WorldStateSnapshot.Dispose()`** — release an unconsumed checkpoint without restoring it
- **`WorldStateSnapshot.IsRecycled`** — check whether a lease is no longer valid
- `RestoreState` throws `InvalidOperationException` if the lease was already consumed or belongs to another world

### Contract: CommandStream frames across CaptureState and RestoreState

`CaptureState()` rejects a World with outstanding real-id reservations (`InvalidOperationException`)
**before** taking a snapshot lease. It does not require every stream to be empty: a pure
`Set` frame, deferred-only draft, or fully cancelled draft may be captured, but stream buffers
are not part of the checkpoint.

A successful `RestoreState()` advances the World's command timeline. A stream with an active
frame recorded on the old timeline rejects `Validate()`, `Submit()`, `Snapshot()`,
`SnapshotInto()`, further reservation/Clone, and cancellation
of a pending entity with `InvalidOperationException`, even if the original entity is still alive.
Ordinary `Add`/`Set`/`Remove` on existing handles may append to the old frame, but cannot make
it consumable. An empty stream can continue to be used. `Clear()` safely discards a stale frame
without releasing a reservation that the restored World may have reassigned to another stream;
the **same** stream can then
record and consume a new frame. Do not submit or keep recording the old frame.

```csharp
var checkpoint = world.CaptureState();
stream.Set(entity, new Position(1, 1)); // no real-id reservation
world.RestoreState(checkpoint);
// stream.Submit();                      // throws: old recorded frame
stream.Clear();                          // discard it safely
stream.Set(entity, new Position(2, 2)); // new timeline, if entity is alive
stream.Submit();
```

Explicit `Replay(delta)` of a saved historical
delta remains permitted; the caller must ensure that the target World's history and allocator
are compatible. `RestoreState()` does not make previously held `Entity` handles, refs, spans,
or `EntitySlot.Value` safe to reuse across the rollback. A `Snapshot()` → `Clear()` → own
`Replay(delta, resolveSlots: true)` flow can still resolve its registered slots after restore.

---

## WorldSnapshot

[`MiniArch.Core`] Binary world serialization.

| Method | Description |
|---|---|
| `Save(Stream, World)` | Write a canonical version-5 snapshot followed by CRC32 |
| `Load(Stream)` | Strictly validate a v5 snapshot and return a new `World` |
| `SaveCheckpoint(Stream, World)` | Write a lockstep checkpoint at a completed frame boundary, preserving physical row order and ID recycling order |
| `LoadCheckpoint(Stream)` | Validate a lockstep checkpoint and return a new `World` for catch-up; rejects canonical archives |

### Catching up a replica

`Save` sorts each archetype by ID. This is desirable for persistence, but an uninterrupted peer may have a different physical row order. Even with equal `CanonicalChecksum()` values, the next `Destroy(query)` can then recycle IDs in a different order. Use the **checkpoint pair** when other peers keep running. Checkpoint v1 has its own magic and CRC32, shares the v5 field codec and writes rows in physical order. Neither reader accepts the other format.

1. Finish recording, consuming and simulating frame N on the source. Save the checkpoint and retain the complete ordered frame history starting at N+1. Outstanding real-ID reservations are rejected; other pending commands are not captured.
2. Use compatible builds and register component types in identical order **before loading**. `FrameDelta` uses process-local component IDs. Supply a bounded stream containing exactly one checkpoint: both readers copy to EOF. Apply transport size limits before loading.
3. Load into a fresh candidate, rebind queries and streams, and restore external state (frame, RNG, inputs, player roster). For each subsequent frame, validate received deltas, replay in host order and run the same systems. A checkpoint does not contain external state, command buffers, caches or raw padding.
4. Check **both** `Checksum()` (physical rows) and `CanonicalChecksum()` (including the ordered free list) against the authority at the same frame before switching. Discard a failed candidate; Replay is not transactional.

See [BulletLockstep slice 10](../samples/BulletLockstep.Demo/Program.cs) for a running example. This is replica catch-up, not a transport, player admission or schema migration protocol.

### Canonical archives

`World.Checksum()` and `World.CanonicalChecksum()` are the checksum entry points.

Version 5 encodes unmanaged component **fields**, not raw CLR struct memory. Primitive
values use fixed-width little-endian encoding; padding, offsets, alignment, declaration
order, and runtime component registration ids are not part of the wire format. Nested
unmanaged structs, fixed buffers, and inline arrays are supported. Pointer/native-sized,
recursive, AutoLayout, managed, and overlapping shapes used by non-empty archetypes are
rejected without a raw fallback. Types found only in empty archetypes are neither serialized
nor schema-validated.

`Load` accepts only v5; v3/v4 files must be regenerated or migrated by the application.
CRC32 detects corruption but is not a schema-migration mechanism. Exact type identity and
canonical field shape must match the local component type.

The canonical payload describes **non-empty archetypes only**: an archetype left empty by
`Destroy` or by `RestoreState` contributes neither an archetype entry nor a schema entry, so
two worlds that differ only by such leftovers produce the same `CanonicalChecksum()` and the
same `Save` bytes. The initial archetype capacity, every slot version, a hierarchy-count field fixed at zero,
and the ordered free list are still part of the payload. Older v5 files with a zero hierarchy
count remain readable; files with nonzero hierarchy counts are rejected rather than silently
losing relations. Older FrameDelta `0x04`/`0x05` relationship operations are likewise rejected
without changing the other opcode numbers or layouts. For migration, use an older
hierarchy-capable version to export relations first ([details](../.knowledge/kb-hierarchy-runtime.md)).
Snapshots written by older v5 builds that *do* contain
empty archetypes still load; re-saving such a world normalizes those entries away, so the
original bytes are not preserved. `Checksum()` is unchanged — it already ignored empty
archetypes.

---

## EntityAccessor

[`MiniArch.Core`] Ref struct for batched multi-component access on a single entity. Obtained via `World.Access(entity)`.

```csharp
var accessor = world.Access(entity);
ref var pos = ref accessor.Get<Position>();
ref var vel = ref accessor.Get<Velocity>();
accessor.Get<Health>() = new Health(100); // Get returns a writable ref
bool hasArmor = accessor.Has<Armor>();
```

---

## ComponentSchema

[`MiniArch`] Development/debugging utility for cross-version compatibility checks.

| Method | Description |
|---|---|
| `Fingerprint()` | Returns `byte[]` — 32-byte SHA-256 of the global `ComponentRegistry` (id→type mapping) |
| `Export()` | Export the registered component schema as a portable type-name blob |
| `Import(byte[])` | Resolve and register an exported schema, returning types in schema order |

```csharp
var fp = ComponentSchema.Fingerprint();
if (!fp.AsSpan().SequenceEqual(peerFp))
    Console.WriteLine("Registry divergence — different builds?");
```

---

## IChunkForEach (zero-alloc chunk iteration)

[`MiniArch`] Implement `OnChunk(ChunkView)` on a `struct`; the JIT specialises the call site, removing delegate allocations. Parallel iteration also reuses its dispatch state: cached delegates and struct jobs allocate no library objects after warming the calling thread, job type, nesting depth, and capacities. First use, growth, exceptions, and allocations made by callbacks or their execution-context notifications are not covered.

`ForEachChunkParallel` splits the matched rows into ranges of at most `ceil(rows / ProcessorCount)` and never calls back on an empty chunk, so a callback may receive a row range of a chunk rather than the whole chunk. Every call flows and restores the captured execution context, and callback failures always surface as `AggregateException`, even for a single partition. With explicit `ExecutionContext.SuppressFlow()`, callback changes on the calling thread can remain visible. A parallel query started from inside a parallel callback runs inline on that callback thread.

```csharp
var job = new MoveJob();
query.ForEachChunk(ref job);         // sequential; zero alloc
query.ForEachChunkParallel(job);     // parallel; workers share one by-value copy

// Type declaration (after top-level statements)
readonly struct MoveJob : IChunkForEach
{
    public void OnChunk(ChunkView chunk)
    {
        var pos = chunk.GetSpan<Position>();
        var vel = chunk.GetSpan<Velocity>();
        for (int i = 0; i < pos.Length; i++)
            pos[i] = new Position(pos[i].X + vel[i].X, pos[i].Y + vel[i].Y);
    }
}
```

Stateful accumulation supported on the sequential path (fields visible across chunks via `ref`):

```csharp
var sum = new SumJob();
query.ForEachChunk(ref sum);
Console.WriteLine(sum.Total);

// Stateful job struct
struct SumJob : IChunkForEach
{
    public float Total;
    public void OnChunk(ChunkView chunk) { /* accumulate */ }
}
```

---

## Constraints

- `default(Entity)` is invalid; real entities start at `Version = 1`
- `World.IsAlive(entity)` is the authoritative validity check
- `Destroy(Entity)` removes only that entity; bulk `Destroy(span)` and `Destroy(query)` remove their explicitly selected entities, not entities reached through component `Entity` references
- `ChunkView.GetSpan<T>` does not check in Release that the chunk has `T`; use `TryGetSpan<T>` for optional components
- `CommandStream.Add<T>` is strict at consume time: adding a component already present on a surviving entity throws when that operation is applied; earlier commands in the same submit may already have mutated the World (call `Validate()` first for component-presence preflight)
- `Set<T>()` throws if the entity does not have the component; use `Add<T>()` to add a new component
- `WorldSnapshot` only supports unmanaged component types
- `World.RestoreState(snapshot)` throws if `snapshot.IsRecycled` is `true`
- `CaptureState()` requires no outstanding real-id reservations; after `RestoreState()`, discard an old recorded frame with `CommandStream.Clear()` before reusing that stream — see [Rollback contract](#contract-commandstream-frames-across-capturestate-and-restorestate)

---

## Concurrency

| API | Semantics | Notes |
|---|---|---|
| `Query` / ordered queries | MT-Read | World must not mutate concurrently |
| `CommandStream` recording | Single-threaded | No concurrent callers |
| `CommandStream.Submit()` | Exclusive | Single-threaded |
| `World` mutation API | Not concurrent | No concurrent writes |
