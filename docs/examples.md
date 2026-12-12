# MiniArch Examples

Each example below is self-contained: it defines its own component types, creates its own `World`, and can be pasted into a `dotnet new console` project with `MiniArch` installed.

> In each example, type declarations (structs, etc.) must appear **after** all top-level executable statements — this is required by C# top-level-statement syntax.

---

## 1. Basic CRUD

Create, read, update, delete entities and their components.

```csharp
using MiniArch;

var world = new World();
var entity = world.Create(new Position(0, 0), new Health(100));

// Read
Position pos = world.Get<Position>(entity);
bool hasHealth = world.Has<Health>(entity);

// Update (component must exist for Set)
world.Set(entity, new Position(10, 20));
ref var hp = ref world.GetRef<Health>(entity);  // zero-copy in-place
hp = new Health(hp.Value - 10);

// Delete
world.Remove<Health>(entity);   // remove component (archetype migration)
world.Destroy(entity);          // remove entity entirely

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
```

---

## 2. Entity Iteration

```csharp
using MiniArch;

var world = new World();
world.Create(new Position(1, 2), new Health(100));
world.Create(new Position(3, 4), new Health(50));

// Entity-level iteration
var query = world.Query(new QueryDescription().With<Position>());
foreach (var entity in query)
{
    Position pos = world.Get<Position>(entity);
    Console.WriteLine(pos);
}

// Chunk-level iteration (fast path — direct span access)
foreach (var chunk in query.GetChunks())
{
    var positions = chunk.GetSpan<Position>();
    for (int i = 0; i < positions.Length; i++)
        positions[i] = new Position(positions[i].X + 1, positions[i].Y + 1);
}

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
```

---

## 3. Sorted Query

Iterate entities sorted by entity ID or by component value.

```csharp
using MiniArch;

var world = new World();
world.Create(new Position(5, 5), new Health(30));
world.Create(new Position(1, 2), new Health(100));

var query = world.Query(new QueryDescription().With<Health>());

// By entity ID (ascending)
foreach (var e in query.OrderByEntityId())
    Console.WriteLine(world.Get<Health>(e));

// By component value (batch-linear scan, then sort)
foreach (var e in query.OrderByComponent<Health>((a, b) => a.Value.CompareTo(b.Value)))
    Console.WriteLine(world.Get<Health>(e));

readonly record struct Health(int Value);
readonly record struct Position(float X, float Y);
```

---

## 4. Change Tracking (Watch Pull-Event API)

Detect value changes and structural transitions using the pull-event Watch API. Perfect for UI systems (health bars, damage numbers) and reactive logic (trigger on `Entered`/`Exited`).

```csharp
using MiniArch;

var world = new World();
var player = world.Create(new Health(100), new Position(0, 0));
var enemy = world.Create(new Health(50), new EnemyTag());

// ── ChangeWatch: track Health value changes on alive enemies ───────────
// HealthChangeHandler (declared at the end) counts and prints old/new pairs.
var hpWatch = world.Watch<Health, Health, HealthChangeHandler>(
    new QueryDescription().With<Health>().With<EnemyTag>().Without<Dead>());
hpWatch.Snapshot(world);

world.Set(player, new Health(80));   // excluded — no EnemyTag
world.Set(enemy, new Health(30));    // tracked — value changed

hpWatch.Diff(world);
// Output: Entity(1, v1): 50 → 30
Console.WriteLine($"Changes: {hpWatch.Handler.ChangeCount}"); // 1

// ── TransitionWatch: detect entities entering/exiting a filter ────────
// UIRemovalHandler (declared at the end) counts exits.
var tWatch = world.Watch<UIRemovalHandler>(
    new QueryDescription().With<Health>().With<EnemyTag>());
tWatch.Snapshot(world);

world.Destroy(enemy);    // enemy exits the tracked set
world.Set(player, new Health(70)); // value-only; no transition

tWatch.Diff(world);
// Output: Entity(1, v1) Exited

// ── Handler mutation via ref ──────────────────────────────────────────
ref var handler = ref hpWatch.Handler;
Console.WriteLine($"Before reset: {handler.ChangeCount}"); // 1
handler.ChangeCount = 0;

// ── Snapshot again to advance baseline ────────────────────────────────
hpWatch.Snapshot(world);  // re-baseline at current values
world.Set(player, new Health(60));
hpWatch.Diff(world);
Console.WriteLine($"After re-baseline: {hpWatch.Handler.ChangeCount}"); // 0 (player excluded by filter)

// Handler struct accumulates old/new pairs for later processing.
struct HealthChangeHandler : IChangeHandler<Health, Health>
{
    public int ChangeCount;
    // Identity projection: compare the whole component.
    public Health Project(in Health component) => component;
    public void OnChange(World world, Entity entity, in Health oldValue, in Health newValue)
    {
        ChangeCount++;
        Console.WriteLine($"{entity}: {oldValue.Value} → {newValue.Value}");
    }
}

struct UIRemovalHandler : ITransitionHandler
{
    public int ExitedCount;
    public void OnChange(World world, Entity entity, TransitionKind kind)
    {
        if (kind == TransitionKind.Exited) ExitedCount++;
        Console.WriteLine($"{entity} {kind}");
    }
}

readonly record struct Health(int Value);
readonly record struct Position(float X, float Y);
readonly record struct EnemyTag;
readonly record struct Dead;
```

> **Performance:** Watch types have **zero overhead** when unused — no per-write branching cost, no registry allocation. `Snapshot` scans the matching entities once; `Diff` rescans and dispatches callbacks. After warm-up, steady-state cycles allocate zero heap memory.

---

## 4b. Projected ChangeWatch

When you want to track only a specific field or a computed value from a component, project it in the handler instead of returning the whole component.

```csharp
using MiniArch;

var world = new World();
var entity = world.Create(new Position(10, 20));

// XProjector (declared at the end) projects only the X coordinate from Position
var watch = world.Watch<Position, float, XProjector>();
watch.Snapshot(world);

world.Set(entity, new Position(15, 20)); // X changed: 10 → 15
world.Set(entity, new Position(15, 30)); // only Y changed; no callback

watch.Diff(world);
// Output: Entity(0, v1): X 10 → 15
Console.WriteLine($"Changes: {watch.Handler.ChangeCount}"); // 1

struct XProjector : IChangeHandler<Position, float>
{
    public int ChangeCount;
    public float Project(in Position pos) => pos.X;
    public void OnChange(World world, Entity entity, in float oldValue, in float newValue)
    {
        ChangeCount++;
        Console.WriteLine($"{entity}: X {oldValue} → {newValue}");
    }
}

readonly record struct Position(float X, float Y);
```

---

## 5. CommandStream

Record deferred mutations and apply them in one batch. MiniArch's sole
deferred recorder — flat byte stream, single-pass Set.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var entity = world.Create(new Position(0, 0));

var stream = new CommandStream(world);
stream.Set(entity, new Position(10, 20));
stream.Add(entity, new Velocity(5, 6));
stream.Submit();

Console.WriteLine(world.Get<Position>(entity)); // Position { X = 10, Y = 20 }

// Extract delta without applying, then discard
stream.Set(entity, new Position(99, 99));
FrameDelta delta = stream.Snapshot();
stream.Clear();

// Authority: encode the frame for mirrors, then apply it locally
var mirrorDelta = new FrameDelta();               // reuse across frames
stream.Set(entity, new Position(42, 42));
stream.SnapshotInto(mirrorDelta);                 // real-id delta, World untouched
stream.Submit();

// For lockstep scenarios with placeholder entity IDs:
var lockstep = new CommandStream(world, deferredEntities: true);
var slot = lockstep.Track(lockstep.Create());
lockstep.Add(slot.Value, new Health(100));
lockstep.Submit();  // slot.Value auto-resolves from placeholder → real

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);
readonly record struct Health(int Value);
```

---

## 6. Deterministic Replay (FrameDelta)

Record world mutations in deferred mode (placeholder entities), then replay
on the same world to produce identical state.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
world.Create(new Position(1, 2), new Health(100));

// Record Set operations in deferred mode
var stream = new CommandStream(world, deferredEntities: true);
var slot = stream.Track(stream.Create());
stream.Add(slot.Value, new Health(50));
stream.Set(new Entity(0, 1), new Position(10, 20));

// Snapshot: extract delta and discard recorded commands
FrameDelta delta = stream.Snapshot();
stream.Clear();

// Replay: the delta is applied, producing identical state
// resolveSlots: true updates the tracked EntitySlot from placeholder→real
stream.Replay(delta, resolveSlots: true);

// slot.Value is now the real entity ID assigned during replay
Console.WriteLine(world.Get<Health>(slot.Value)); // Health { Value = 50 }
Console.WriteLine(world.Get<Position>(new Entity(0, 1))); // Position { X = 10, Y = 20 }

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
```

---

## 7. Placeholder Resolution (EntitySlot)

In lockstep mode, new entities get placeholder IDs during recording that
resolve to real IDs on Submit — ensuring deterministic ID assignment across hosts.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var stream = new CommandStream(world, deferredEntities: true);

// Track returns an EntitySlot that auto-resolves
var slot = stream.Track(stream.Create());
Console.WriteLine($"Before Submit: {slot.Value}");  // placeholder Entity(-1, ...)

stream.Add(slot.Value, new Health(100));
stream.Submit();

Console.WriteLine($"After Submit: {slot.Value}");   // real Entity(0, v1)
Console.WriteLine(world.Get<Health>(slot.Value));   // Health { Value = 100 }

readonly record struct Health(int Value);
```

---

## 8. EntitySlot Across Multiple Frames

An `EntitySlot` obtained from `Track()` persists across frames — you hold the same struct and its `.Value` keeps returning the real entity after each Submit, without re-registering.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var stream = new CommandStream(world, deferredEntities: true);

// Frame 1: create, track, submit — slot resolves from placeholder → real
var slot = stream.Track(stream.Create());
stream.Add(slot.Value, new Health(100));
stream.Submit();

Console.WriteLine($"Frame 1: {slot.Value}"); // Entity(0, v1) — resolved
Console.WriteLine(world.Get<Health>(slot.Value)); // Health { Value = 100 }

// Frame 2: use the same slot.Value directly — no re-Track needed
var stream2 = new CommandStream(world);
stream2.Set(slot.Value, new Health(50));
stream2.Submit();

Console.WriteLine($"Frame 2: {world.Get<Health>(slot.Value)}"); // Health { Value = 50 }

// Track on an already-real entity: zero heap alloc (inline Entity mode)
var alias = stream2.Track(slot.Value);
Console.WriteLine(alias.Value); // Entity(0, v1) — same entity, zero alloc

readonly record struct Health(int Value);
```

> **Performance:** `Track()` allocates a heap `Slot` only for placeholders (deferred mode). Calling `Track()` on a real entity stores the `Entity` inline — no allocation. In practice this means you can `Track()` unconditionally without worrying about GC pressure in steady-state frames.

---

## 9. Forgetting `resolveSlots: true`

`Replay()` defaults to `resolveSlots: false`. If your delta contains placeholders that you tracked, the slot stays unresolved — you get back a placeholder `Entity(-1, …)` instead of the real entity.

```csharp
using MiniArch;
using MiniArch.Core;

// ── BUG: default resolveSlots: false leaves slot unresolved ──────────────
var world = new World();
var stream = new CommandStream(world, deferredEntities: true);

var slot = stream.Track(stream.Create());
stream.Add(slot.Value, new Health(100));

FrameDelta delta = stream.Snapshot();
stream.Clear();

stream.Replay(delta);  // default: resolveSlots = false — slot NOT resolved

Console.WriteLine(slot.Value.IsPlaceholder); // True — still a placeholder!
Console.WriteLine(slot.Value.Id);            // -1  — cannot use this to access the entity

// ── FIX: pass resolveSlots: true on your own delta ────────────────────────
var world2 = new World();
var stream2 = new CommandStream(world2, deferredEntities: true);

var slot2 = stream2.Track(stream2.Create());
stream2.Add(slot2.Value, new Health(100));

FrameDelta delta2 = stream2.Snapshot();
stream2.Clear();

stream2.Replay(delta2, resolveSlots: true);

Console.WriteLine(slot2.Value.IsPlaceholder);    // False — resolved!
Console.WriteLine(world2.Get<Health>(slot2.Value)); // Health { Value = 100 }

readonly record struct Health(int Value);
```

> **Rule of thumb:** Pass `resolveSlots: true` only when replaying **this stream's own delta**, the one its last `Snapshot()` + `Clear()` produced. Replay every peer delta with the default `false`. Every placeholder stream numbers its placeholders from seq 0, so a peer's delta uses the same placeholder numbers as yours: `Replay(peerDelta, resolveSlots: true)` binds your tracked slots to the **peer's** new entities and consumes the registrations, and the later replay of your own delta can no longer resolve them.

---

## 10. Rollback (CaptureState / RestoreState)

Zero-alloc in-place rollback for GGPO-style prediction. Value leases reference pooled payloads.

```csharp
using MiniArch;

var world = new World();
var entity = world.Create(new Position(0, 0));

var handle = world.CaptureState();  // save

world.Set(entity, new Position(10, 10));
Console.WriteLine(world.Get<Position>(entity)); // Position { X = 10, Y = 10 }

world.RestoreState(handle);         // revert, handle recycled
Console.WriteLine(world.Get<Position>(entity)); // Position { X = 0, Y = 0 }

// handle.IsRecycled is now true; calling RestoreState again throws

// For branching / long-lived checkpoints, use World.Clone():
var branch = world.Clone();

readonly record struct Position(float X, float Y);
```

> **CommandStream rollback contract.** `CaptureState()` rejects outstanding real-id reservations,
> not every recorded command: pure `Set` and deferred-only frames can coexist with a checkpoint.
> Once `RestoreState()` succeeds, an old active frame cannot be consumed; reservation, Clone and
> pending cancellation reject it. Existing-entity commands may still append but remain stale.
> Discard the frame with `Clear()`; the same stream can then record for the restored World.
>
> ```csharp
> var stream = new CommandStream(world);
> var rollback = world.CaptureState();
> stream.Set(entity, new Position(1, 1));
> world.RestoreState(rollback);
> // stream.Submit();                    // throws: old timeline
> stream.Clear();                        // safe even after restore
> stream.Set(entity, new Position(2, 2));
> stream.Submit();                       // new timeline
> ```
>
> A live `Entity`, ref, span or `EntitySlot.Value` retained from before restore is not guaranteed
> valid afterward; confirm identity against the restored World. Full contract →
> [docs/api.md — Rollback contract](api.md#contract-commandstream-frames-across-capturestate-and-restorestate).

---

## 11. WorldSnapshot (Binary Serialization)

Save and restore the entire world state.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
world.Create(new Position(1, 2), new Health(100));

using var stream = new MemoryStream();
WorldSnapshot.Save(stream, world);

stream.Position = 0;
var loaded = WorldSnapshot.Load(stream);
Console.WriteLine(loaded.Get<Position>(new Entity(0, 1))); // Position { X = 1, Y = 2 }

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
```

Useful for replays, save files, and cross-process communication.

---

## 12. Ordinary Entity References

An `Entity` stored in a component is a reference, not an ownership edge. Destroying the target does not destroy or rewrite the referring entity.

```csharp
using MiniArch;

var world = new World();
var target = world.Create(new Position(0, 0));
var follower = world.Create(new Follow(target));

Console.WriteLine(world.Get<Follow>(follower).Target == target); // True
world.Destroy(target);
Console.WriteLine(world.IsAlive(follower)); // True — no cascade
Console.WriteLine(world.IsAlive(world.Get<Follow>(follower).Target)); // False

readonly record struct Position(float X, float Y);
readonly record struct Follow(Entity Target);
```

For old parent-child data and migration, see [the removal boundary](../.knowledge/kb-hierarchy-runtime.md).

---

## 13. EntityAccessor (Batched Multi-Component Access)

Access multiple components on the same entity without repeated lookups.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var entity = world.Create(new Position(0, 0), new Velocity(1, 2), new Health(100));

var accessor = world.Access(entity);
ref Position pos = ref accessor.Get<Position>();
ref Velocity vel = ref accessor.Get<Velocity>();
accessor.Get<Health>() = new Health(80);  // Get returns a writable ref
bool hasArmor = accessor.Has<Armor>();  // false

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);
readonly record struct Health(int Value);
readonly record struct Armor(int Value);
```

---

## 14. Parallel Chunk Iteration (IChunkForEach)

Multi-threaded chunk processing with zero-allocation via struct jobs.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
for (int i = 0; i < 1000; i++)
    world.Create(new Position(i, i), new Velocity(1, 1));

// Stateless job — run in parallel
var query = world.Query(new QueryDescription().With<Position>().With<Velocity>());
query.ForEachChunkParallel(new MoveJob());

// Stateful accumulation (sequential only — ref allows sharing across chunks)
var sum = new SumJob();
query.ForEachChunk(ref sum);
Console.WriteLine($"Total distance: {sum.Total}");

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);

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

struct SumJob : IChunkForEach
{
    public float Total;
    public void OnChunk(ChunkView chunk)
    {
        var pos = chunk.GetSpan<Position>();
        for (int i = 0; i < pos.Length; i++)
            Total += MathF.Sqrt(pos[i].X * pos[i].X + pos[i].Y * pos[i].Y);
    }
}
```

> **Note:** For stateful jobs on the parallel path, write to external shared
> state (e.g. `ConcurrentBag<T>`), thread-local storage with explicit merge,
> or a thread-safe collector. The struct is captured by value into the
> `Parallel.For` closure — all workers share the same captured copy. Mutating
> the struct's own fields is a data race on the closure copy, and the caller's
> variable is never updated.

---

## 15. Authority Server + Mirror Clients

A single source host (authority) records and applies commands locally, then distributes a **real-id delta** to mirror clients. Mirrors replay verbatim — their ID allocators stay synchronized because they replay every delta from frame 0.

```csharp
using MiniArch;
using MiniArch.Core;

// ── Authority server ──────────────────────────────────────────────────
var authority = new World();
var authStream = new CommandStream(authority);
var player = authStream.Create();
authStream.Add(player, new Position(100, 200));

// Encode the frame for mirrors, then apply it locally. A frame loop reuses
// one FrameDelta; the authority never replays its own real-id delta.
var delta = new FrameDelta();
authStream.SnapshotInto(delta);
authStream.Submit();

Console.WriteLine(delta.OperationCount); // 2 (Reserve + Create; components ride in the Create payload)
Console.WriteLine(delta.IsEmpty);    // False

// ── Mirror clients start from empty and replay ────────────────────────
var mirror = new World();
new CommandStream(mirror).Replay(delta);

// All mirrors converge to identical logical state
Console.WriteLine(mirror.Get<Position>(new Entity(0, 1))); // Position { X = 100, Y = 200 }

// Both worlds followed the same allocator/schema transitions, so their exact
// v5 persistence state must match as well as their live entity state.
byte[] authHash = authority.CanonicalChecksum();
byte[] mirHash  = mirror.CanonicalChecksum();
Console.WriteLine(Convert.ToHexString(authHash) == Convert.ToHexString(mirHash)); // True

// Multiple mirrors: create N worlds, replay the same delta on each
for (var i = 0; i < 3; i++)
{
    var m = new World();
    new CommandStream(m).Replay(delta);
}

readonly record struct Position(float X, float Y);
```

> **Key constraint:** Replay every frame from the same starting state (here, an empty world). To join an uninterrupted match, start from a [row-preserving checkpoint](api.md#catching-up-a-replica) instead and replay every subsequent frame. A mismatched allocator can cause Replay to throw.

---

## 16. P2P Lockstep Multi-Host

Each peer owns an independent `World` + independent ID allocator. A stream constructed with `deferredEntities: true` makes `Create()` return **placeholder** entities (`Entity(-1, seq)`). Each peer `Snapshot`s a placeholder delta, exchanges deltas with all peers, then each replays every delta (including its own) in deterministic host-ID order.

```csharp
using MiniArch;
using MiniArch.Core;

// Three lockstep peers — each owns an independent world + id allocator
var peers = new LockstepHost[3];
for (var i = 0; i < peers.Length; i++)
    peers[i] = new LockstepHost(i);

// ── Frame 0: each peer records its own player ─────────────────────────
Entity? firstPlayer = null;
for (var i = 0; i < peers.Length; i++)
{
    var p = peers[i].Stream.Create();               // placeholder Entity(-1, 0)
    peers[i].Stream.Add(p, new PlayerTag(i));
    peers[i].Stream.Add(p, new Position(i * 100, 0));
    if (i == 0) firstPlayer = p;                    // save for EntitySlot tracking
}

// Track the first host's player to capture the real ID after replay
var slot = peers[0].Stream.Track(firstPlayer!.Value);
Console.WriteLine(slot.Value.IsPlaceholder); // True — still deferred

// ── Snapshot placeholder deltas (do NOT Submit) ───────────────────────
var deltas = new FrameDelta[peers.Length];
for (var i = 0; i < peers.Length; i++)
{
    deltas[i] = peers[i].Stream.Snapshot();
    peers[i].Stream.Clear();     // discard recorded commands, keep replay state
}

// ── Each peer replays ALL deltas in deterministic host-id order ───────
for (var host = 0; host < peers.Length; host++)
    for (var source = 0; source < peers.Length; source++)
        peers[host].Stream.Replay(deltas[source], resolveSlots: source == host);

// EntitySlot resolved: slot.Value is now the real entity ID in each host's world
Console.WriteLine(slot.Value.IsPlaceholder); // False
Console.WriteLine(slot.Value.Id);            // 0

// All peers agree on state
Console.WriteLine(peers[0].World.Get<Position>(new Entity(0, 1))); // Position { X = 0, Y = 0 }
Console.WriteLine(peers[1].World.Get<Position>(new Entity(0, 1))); // Position { X = 0, Y = 0 }

// ── Checksums match across all hosts ─────────────────────────────────
var refHash = peers[0].World.CanonicalChecksum();
for (var i = 1; i < peers.Length; i++)
{
    var hash = peers[i].World.CanonicalChecksum();
    Console.WriteLine(Convert.ToHexString(refHash) == Convert.ToHexString(hash)); // True
}

// Helper type — placed after all top-level statements
sealed class LockstepHost
{
    public int HostId { get; }
    public World World { get; }
    public CommandStream Stream { get; }
    public LockstepHost(int hostId)
    {
        HostId = hostId;
        World = new World();
        Stream = new CommandStream(World, deferredEntities: true);
    }
}

readonly record struct PlayerTag(int HostId);
readonly record struct Position(float X, float Y);
```

> The **canonical lockstep pattern**: each host records on a `deferredEntities: true` stream, `Snapshot`s a placeholder delta, `Clear`s its stream, then `Replay`s every peer's delta (own + others) in a fixed order. Because each host maps `seq → local id` independently, there is no single point of failure and no id-sync protocol — the ECS guarantees deterministic entity IDs per host.

---

## 17. Relay-Only Source Host

The source records commands but **never applies them locally via `Submit`**. Instead it calls `Snapshot()` + `Clear()` to produce a delta without mutating its own world, then later `Replay`s its own delta alongside all peer deltas — guaranteeing the source follows exactly the same replay path as every other host.

```csharp
using MiniArch;
using MiniArch.Core;

var sourceWorld = new World();
var stream = new CommandStream(sourceWorld, deferredEntities: true);

// Source records actions (never submits)
var bullet = stream.Create();
stream.Add(bullet, new Position(100, 200));
stream.Add(bullet, new Velocity(10, 0));

// Snapshot → Clear — source world is untouched
var sourceDelta = stream.Snapshot();
stream.Clear();
Console.WriteLine(sourceWorld.EntityCount); // 0

// ── Distribution: peer replays the delta ──────────────────────────────
var peer = new World();
new CommandStream(peer).Replay(sourceDelta);
Console.WriteLine(peer.Get<Position>(new Entity(0, 1))); // Position { X = 100, Y = 200 }

// ── Source replays its own delta (same path as peers) ─────────────────
new CommandStream(sourceWorld).Replay(sourceDelta);
Console.WriteLine(sourceWorld.Get<Position>(new Entity(0, 1))); // Position { X = 100, Y = 200 }

// Source and peer are byte-identical
Console.WriteLine(Convert.ToHexString(sourceWorld.CanonicalChecksum())
               == Convert.ToHexString(peer.CanonicalChecksum())); // True

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);
```

> This pattern is essential for **relay servers** or **GGPO** where the source host must not diverge from peers by taking a different execution path. The source produces a delta, hands it off, then replays it back alongside all other deltas — everyone sees the same ops in the same order. Self-replay needs a `deferredEntities: true` stream: a real-id delta carries the source's own reservations, so a real-id producer encodes its frame with `SnapshotInto(delta)` (or `Snapshot()`), applies it with `Submit()` (see §15), and `Replay` rejects its own real-id delta.

---

## 18. Delta Wire Transport & Registry Handshake

Shows the full round-trip for shipping a `FrameDelta` over the network: `AsSpan()` for zero-copy wire format, `Deserialize()` on the receiving side, `Validate()` as defense-in-depth against malformed deltas (important for untrusted peers), and `ComponentSchema.Fingerprint()` to verify registry compatibility at connect time.

```csharp
using MiniArch;
using MiniArch.Core;

// ── Producer side ─────────────────────────────────────────────────────
var sourceWorld = new World();
var sourceStream = new CommandStream(sourceWorld);
var e = sourceStream.Create();
sourceStream.Add(e, new Health(100));
sourceStream.Add(e, new Position(10, 20));

var delta = sourceStream.Snapshot();
sourceStream.Clear();

// Zero-copy wire format — send this span over Socket/UDP
var wireBytes = delta.AsSpan();

// ── Consumer side (potentially untrusted source) ──────────────────────
// 1. Deserialize from wire bytes (reuse one FrameDelta across frames)
var received = new FrameDelta();
received.Deserialize(wireBytes);

// 2. Validate structural integrity (safe for untrusted deltas)
received.Validate();
// Throws InvalidOperationException if:
//   - Create missing preceding Reserve
//   - component data size mismatch
//   - unknown component type id
//   - duplicate component types in a Create payload
//   - placeholder seq outside valid range, etc.

// 3. Replay into a fresh world
var targetWorld = new World();
new CommandStream(targetWorld).Replay(received);
Console.WriteLine(targetWorld.Get<Health>(new Entity(0, 1))); // Health { Value = 100 }

// ── Registry handshake (do once at connect time) ──────────────────────
// In real code, exchange fingerprint bytes between peers before exchanging deltas.
// Here we compare two local fingerprints (same binary, so they match):
var fpLocal = ComponentSchema.Fingerprint();
var fpRemote = ComponentSchema.Fingerprint(); // would come from peer in practice
if (!fpLocal.AsSpan().SequenceEqual(fpRemote))
    Console.WriteLine("WARNING: ComponentRegistry divergence — are peers on the same build?");
else
    Console.WriteLine("Registry compatible — safe to exchange deltas");

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
```

> **Security note:** Always call `Validate()` on deltas received from the network before passing them to `Replay()`. The `MaxFrameBytes` (16 MiB) and `MaxOpsPerFrame` (1M) limits prevent OOM attacks. `ComponentSchema.Fingerprint()` uses SHA-256 and helps catch silent registry mismatches during development.

---

## 19. Placeholder as Component Reference (Auto-Resolve)

The signature feature: **store a placeholder entity in another component's `Entity` field**. When the stream is `Submit`ed or `Replay`ed, `EntityFieldResolver` automatically rewrites the placeholder to the real entity — so a frame's `Create` + `Add` with cross-references "just works" without post-processing.

```csharp
using MiniArch;
using MiniArch.Core;
using System.Runtime.InteropServices;

var world = new World();
var stream = new CommandStream(world, deferredEntities: true);

// Create a target entity (returns placeholder)
var target = stream.Create();
stream.Add(target, new Position(500, 500));

// Create a follower that references the target in its component
var follower = stream.Create();
stream.Add(follower, new Follow(target)); // placeholder stored in Entity field
stream.Add(follower, new Position(0, 0));

// Submit: Target field is auto-resolved (placeholder → real entity)
stream.Submit();

// target (created first → Entity(0,1)), follower (created second → Entity(1,1))
ref var follow = ref world.GetRef<Follow>(new Entity(1, 1)); // the follower's Follow component
Console.WriteLine(follow.Target.Id);  // 0 — resolved from placeholder to real target Entity(0,1)
Console.WriteLine(world.Get<Position>(follow.Target)); // Position { X = 500, Y = 500 }

// ── Same thing with Replay (placeholder delta → resolved on every host) ──
var peerWorld = new World();
var peerStream = new CommandStream(peerWorld, deferredEntities: true);
// ... same recording pattern ...
// Snapshot → Replay → same auto-resolution ensures deterministic cross-references

// Structs are LayoutKind.Sequential by default; the attribute only makes that explicit.
// A component with LayoutKind.Auto anywhere in its field graph is rejected.
[StructLayout(LayoutKind.Sequential)]
readonly record struct Position(float X, float Y);

[StructLayout(LayoutKind.Sequential)]
readonly record struct Follow(Entity Target); // Target is auto-resolved by EntityFieldResolver
```

> **Requirements:** The component type and every nested value type must have sequential layout (the C# default for structs) or `LayoutKind.Explicit`. `LayoutKind.Auto` anywhere in the field graph (a user Auto struct, `DateTime`, `ValueTuple`, …) throws `NotSupportedException` when an archetype containing the component is created, for example at `World.Create`/`Add`, whether or not the type contains an `Entity`. Entity references are discovered and resolved at arbitrary nesting depth, including record backing fields, generic wrappers, and `InlineArray` elements.

---

## 20. Deferred Single-Entity Clone + Entity Reference

`CommandStream.Clone(entity)` copies that entity's components into one new entity. On a `deferredEntities: true` stream it returns a placeholder; component `Entity` references to that placeholder resolve when the stream is consumed.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var template = world.Create(new Position(500, 500), new Health(1000));
var stream = new CommandStream(world, deferredEntities: true);

var clone = stream.Clone(template);        // one pending entity, not a subtree
var cloneSlot = stream.Track(clone);
var follower = stream.Create();
var followerSlot = stream.Track(follower);
stream.Add(follower, new Follow(clone)); // ordinary component reference to a placeholder
stream.Submit();

Console.WriteLine(world.Get<Position>(cloneSlot.Value)); // Position { X = 500, Y = 500 }
Console.WriteLine(world.Get<Follow>(followerSlot.Value).Target == cloneSlot.Value); // True

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
readonly record struct Follow(Entity Target);
```

> **Tip:** `EntitySlot` tracks a placeholder's resolved handle. It is not an ECS component or a parent-child relationship.

---

## 21. Deferred Destroy / Cancel Pending

Sometimes you record entities speculatively, then decide not to commit them. `CommandStream.Destroy` on a **placeholder** cancels only that pending entity (marks its batch slot as canceled). It does not cancel other entities that merely reference it.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var stream = new CommandStream(world, deferredEntities: true);

// ── Speculative creation + cancellation ───────────────────────────────
var maybe = stream.Create();
stream.Add(maybe, new Health(100));
// ... condition evaluates to false ...
stream.Destroy(maybe); // cancel the pending entity

stream.Submit();
Console.WriteLine(world.EntityCount); // 0 — nothing materialized

// ── Cancellation affects only the selected pending entity ────────────
var cancelled = stream.Create();
var kept = stream.Create();
var keptSlot = stream.Track(kept);
stream.Destroy(cancelled);
stream.Submit();
Console.WriteLine(world.IsAlive(keptSlot.Value)); // True

// ── Destroy existing (real) entity ────────────────────────────────────
var existing = world.Create(new Health(1));
var destroyStream = new CommandStream(world);
destroyStream.Destroy(existing);
destroyStream.Submit();
Console.WriteLine(world.IsAlive(existing)); // False

readonly record struct Health(int Value);
```

> **Note:** A cancelled pending creation does not materialize. If another effective component value still references its cancelled placeholder, consume-time Entity-reference validation rejects that frame; it never silently removes the reference.

---

## 22. Pending Batch Fast Path + GetSingleton

When you `Create` then `Add`/`Set` multiple components on the same entity in a `CommandStream`, all component data accumulates in the **pending batch buffer** — a single contiguous byte array. `Submit` materializes the entity **once** into the correct archetype, avoiding the per-`Add` archetype migration cost that the immediate `World` API would incur.

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var stream = new CommandStream(world);

// Fast path: all Adds go into the pending batch, Submit materializes once
var fast = stream.Create();
stream.Add(fast, new Health(100));
stream.Add(fast, new Position(10, 20));
stream.Add(fast, new Velocity(1, 0));
// The three writes land in BatchBuf; Submit does a single materialization
// into archetype {Health, Position, Velocity}
stream.Submit();

// Contrast with immediate World API: each Add triggers archetype migration
var slow = world.Create(new Health(200));        // archetype  {Health}
world.Add(slow, new Position(30, 40));           // migrate →  {Health, Position}
world.Add(slow, new Velocity(2, 0));             // migrate →  {Health, Position, Velocity}
// 3 archetype operations vs. 1

// ── GetSingleton convenience ──────────────────────────────────────────
// When exactly one entity has a component, GetSingleton returns its Entity
world.Create(new GameConfig(60));
Entity configEntity = world.GetSingleton<GameConfig>();
var config = world.Get<GameConfig>(configEntity);
Console.WriteLine(config.TickRate); // 60
// Throws if zero or more than one entity has GameConfig

readonly record struct Health(int Value);
readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);
readonly record struct GameConfig(int TickRate);
```

> **Tip:** The `_lastCreated` fast path avoids scanning the pending-batch ID array — `Add`/`Set` on the entity returned by the most recent `Create()` is direct (no dictionary lookup). This is the common case ("create and populate") and is optimized accordingly.

---

## 23. WithAny (OR-match) + Without (Exclusion)

`QueryDescription` supports three filter types: `With<T>` (AND-required), `WithAny<T>` (OR-match — at least one of the listed types must be present), and `Without<T>` (exclusion). These compose freely.

```csharp
using MiniArch;

var world = new World();
world.Create(new Moving(), new Burning(), new Health(100));
world.Create(new Moving(), new Poisoned(), new Health(80));
world.Create(new Moving(), new Health(50));       // no status
world.Create(new Burning(), new Dead());           // excluded — dead
world.Create(new Poisoned(), new Dead());          // excluded — dead

// Moving AND (Burning OR Poisoned) AND NOT Dead
var query = world.Query(
    new QueryDescription()
        .With<Moving>()
        .WithAny<Burning>()
        .WithAny<Poisoned>()
        .Without<Dead>());

Console.WriteLine($"Matching: {CountEntities(world, query)}"); // 2

// Pure exclusion — all alive entities
var alive = world.Query(new QueryDescription().Without<Dead>());
Console.WriteLine($"Alive: {CountEntities(world, alive)}");    // 3

static int CountEntities(World w, Query q)
{
    var count = 0;
    foreach (var _ in q) count++;
    return count;
}

readonly record struct Moving;
readonly record struct Burning;
readonly record struct Poisoned;
readonly record struct Dead;
readonly record struct Health(int Value);
```

> **Performance:** `With<T>` and `Without<T>` are evaluated at the archetype level (bitmask intersection) — O(number of archetypes), not O(entities). `WithAny<T>` identifies archetypes that contain at least one of the listed components, then the entity-level filter defaults to "accept all entities in those archetypes" (since any entity in the archetype has the required components). For fine-grained per-entity OR logic, use entity-level iteration with `Has<T>`.

---

## 24. Multi-Frame Rollback Window (GGPO)

`World.CaptureState()` and `World.RestoreState()` support a ring-buffer rollback window of arbitrary depth — not just single-frame save/restore. Payloads are pooled behind generation-stamped value leases, achieving **zero allocation in steady state**.

```csharp
using MiniArch;
using MiniArch.Core;

const int WindowDepth = 4;
var world = new World();
var ring = new WorldStateSnapshot[WindowDepth];

// Simulate frames: capture before each mutation
// ring[0] = Capture(empty) → Create(Position(0,0))
// ring[1] = Capture(Position(0,0)) → Set(Position(10,0))
// ring[2] = Capture(Position(10,0)) → Set(Position(20,0))
// ring[3] = Capture(Position(20,0)) → Set(Position(30,0))
for (var frame = 0; frame < WindowDepth; frame++)
{
    ring[frame] = world.CaptureState();
    if (frame == 0)
        world.Create(new Position(frame * 10, 0));
    else
        world.Set(new Entity(0, 1), new Position(frame * 10, 0));
}

// Before rollback: world is at final state (frame 3 applied)
Console.WriteLine(world.Get<Position>(new Entity(0, 1))); // Position { X = 30, Y = 0 }

// Restore ring[1] → revert to state BEFORE frame 1 mutation (Position(0,0))
world.RestoreState(ring[1]); // payload returned to pool
Console.WriteLine(world.Get<Position>(new Entity(0, 1))); // Position { X = 0, Y = 0 }

// Consumed lease: IsRecycled is true; calling RestoreState again throws
Console.WriteLine(ring[1].IsRecycled); // True

// ring[2] is still valid (captured at Position(10,0) before frame 2's Set)
world.RestoreState(ring[2]);
Console.WriteLine(world.Get<Position>(new Entity(0, 1))); // Position { X = 10, Y = 0 }

// Release checkpoints that were never restored.
ring[0].Dispose();
ring[3].Dispose();

readonly record struct Position(float X, float Y);
```

> **GGPO pattern:** Keep a ring buffer of `WorldStateSnapshot` leases. Before overwriting a slot, call `ring[slot].Dispose()` to return an unconsumed payload to the pool, then assign `ring[slot] = world.CaptureState()`. On misprediction, `RestoreState(ring[safeFrame])` consumes that lease. Zero GC after warm-up because only payloads are pooled; stale value leases remain invalid even after payload reuse.

---

## 25. World.Clone() Branching + Single-Entity Copy

`World.Clone()` creates a fully independent fork of the entire world — no shared internal arrays. Use it for speculative "what-if" simulation or as an alternative to `CaptureState`/`RestoreState` for long-lived checkpoints. `World.Clone(Entity)` copies only that entity's components into one new entity.

```csharp
using MiniArch;

var world = new World();
var player = world.Create(new Position(0, 0), new Health(100));
var pet = world.Create(new Position(5, 5)); // independent entity

// ── Fork a speculative branch ─────────────────────────────────────────
var branch = world.Clone(); // fully independent copy

// Simulate 5 frames on the branch with "what-if" input
for (var frame = 1; frame <= 5; frame++)
{
    branch.Set(new Entity(0, 1), new Position(frame * 10, 0));
    if (branch.Get<Health>(new Entity(0, 1)).Value <= 0)
        break;
}
Console.WriteLine(branch.Get<Position>(new Entity(0, 1))); // Position { X = 50, Y = 0 }

// Original world is untouched
Console.WriteLine(world.Get<Position>(new Entity(0, 1))); // Position { X = 0, Y = 0 }

// ── Copy one entity's components, not other entities ──────────────────
var standalonePet = world.Clone(pet);
Console.WriteLine(world.Get<Position>(standalonePet)); // Position { X = 5, Y = 5 }
Console.WriteLine(world.IsAlive(player));               // True

readonly record struct Position(float X, float Y);
readonly record struct Health(int Value);
```

> **Clone vs CaptureState:** `World.Clone()` is for **branching** — the result is a new `World` that can outlive the original and be modified independently. `CaptureState`/`RestoreState` is for **in-place rollback** — it copies live rows into pooled buffers and creates no new `World`, but the snapshot is consumed on restore. Use `Clone` when you need both the original and the branch to coexist.

---

## 26. Component Bucket Query

Group entities by a component value using `ComponentBucketQuery<T>`. Safely copy results into a caller-provided `Span<Entity>` — no stale-span risks, zero allocation in steady state.

```csharp
using MiniArch;
using System.Buffers;

var world = new World();

// Create 10k entities split across 4 CardZone values
var card = new Entity[10_000];
for (var i = 0; i < card.Length; i++)
    card[i] = world.Create(new CardZone(i % 4));

// Construct the query — scope covers all entities with CardZone.
var query = new ComponentBucketQuery<CardZone>(world);

// ── Count: an empty destination only counts ──────────────────────
int hand = query.Get(new CardZone(0), default);
int deck = query.Get(new CardZone(1), default);
Console.WriteLine($"Hand: {hand}, Deck: {deck}");

// ── Get with ArrayPool (safe, zero-alloc) ────────────────────────
// Get returns the total match count; retry with a bigger buffer if it did not fit.
Entity[] pool = ArrayPool<Entity>.Shared.Rent(256);
int total = query.Get(new CardZone(2), pool);
if (total > pool.Length)
{
    ArrayPool<Entity>.Shared.Return(pool);
    pool = ArrayPool<Entity>.Shared.Rent(total);
    total = query.Get(new CardZone(2), pool);
}
foreach (var e in pool.AsSpan(0, total))
    Console.WriteLine($"  Id={e.Id}");
ArrayPool<Entity>.Shared.Return(pool);

// ── Get with stackalloc (convenient for small results) ────────────
Span<Entity> buf = stackalloc Entity[64];
int matches = query.Get(new CardZone(3), buf);
Console.WriteLine($"Zone 3: {matches} entities, first {Math.Min(matches, buf.Length)} written");

// ContainsKey stops at the first match.
Console.WriteLine($"Zone 99 exists? {query.ContainsKey(new CardZone(99))}");

// ── Auto-freshness — no Refresh() needed ─────────────────────────
// Move the first 100 zone-0 cards to zone 1.
int moved = 0;
for (int i = 0; i < card.Length && moved < 100; i++)
{
    if (world.GetRef<CardZone>(card[i]).Value == 0)
    {
        world.Set(card[i], new CardZone(1));
        moved++;
    }
}
// Next read automatically reflects the change.
Console.WriteLine($"Zone 0 after move: {query.Get(new CardZone(0), default)} (was {hand})");
Console.WriteLine($"Zone 1 after move: {query.Get(new CardZone(1), default)} (was {deck})");

readonly record struct CardZone(int Value);
```

> **Key points:**
> - `Get` writes into the span **you** provide — no internal buffer, no stale-span trap — and returns the total match count, so an empty span counts only.
> - `ContainsKey` stops at the first match.
> - Every public read re-scans the world for the requested key — correctness is deterministic.
> - Zero GC in steady state when the caller buffer is reused.

---

## 27. Explicit Bulk Destroy

There is no implicit relationship between entities. Select every entity you intend to destroy.

```csharp
using MiniArch;

var world = new World();
var leader = world.Create(new Health(100));
var left = world.Create(new Health(50));
var right = world.Create(new Health(25));

world.Destroy(new[] { left, right }); // explicit targets only
Console.WriteLine(world.IsAlive(leader)); // True
Console.WriteLine(world.IsAlive(left));   // False

world.Destroy(leader);
Console.WriteLine(world.IsAlive(leader)); // False

readonly record struct Health(int Value);
```

If an application models a group, it owns selection and cleanup; MiniArch does not infer membership from ordinary `Entity` references.

---

## 28. Reading Few Targets From Many Entities (Per-Frame Projection)

When many entities read the same few other entities every frame (followers → leaders, units → targets), copy the targets once into a reused array, then index that array in the chunk loop. It replaces one `GetRef` entity lookup per follower with one `Get` per target.

```csharp
using MiniArch;

var world = new World();
var leaders = new Entity[100];
for (var i = 0; i < leaders.Length; i++)
    leaders[i] = world.Create(new Position(i * 10, i * 10), new Velocity(1, 1));
for (var i = 0; i < 20_000; i++)
    world.Create(new Position(i, i), new LeaderIndex(i % leaders.Length)); // dense index into `leaders`

var movers = world.Query(new QueryDescription().With<Position>().With<Velocity>());
var followers = world.Query(new QueryDescription().With<Position>().With<LeaderIndex>());
var leaderPos = new Position[leaders.Length]; // allocate once, reuse every frame

for (var frame = 0; frame < 3; frame++)
{
    // 1. Update targets first (any structural change must be finished before the projection).
    foreach (var chunk in movers.GetChunks())
    {
        var pos = chunk.GetSpan<Position>();
        var vel = chunk.GetSpan<Velocity>();
        for (var i = 0; i < pos.Length; i++)
            pos[i] = new Position(pos[i].X + vel[i].X, pos[i].Y + vel[i].Y);
    }

    // 2. Rebuild the projection EVERY frame: O(targets), no allocation.
    for (var k = 0; k < leaders.Length; k++)
        leaderPos[k] = world.Get<Position>(leaders[k]);

    // 3. Read the projection in the chunk loop: array index instead of entity lookup.
    long sum = 0;
    foreach (var chunk in followers.GetChunks())
    {
        var pos = chunk.GetSpan<Position>();
        var idx = chunk.GetSpan<LeaderIndex>();
        for (var i = 0; i < pos.Length; i++)
        {
            var lp = leaderPos[idx[i].Value];
            sum += (long)(pos[i].X + lp.X);
        }
    }
    Console.WriteLine($"frame {frame}: {sum}");
}

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);
readonly record struct LeaderIndex(int Value);
```

> **When it can pay off**
> - It trades one entity lookup per follower for one `Get` per target plus an array read. The more followers share a target, the more the rebuild is amortized.
> - With about one follower per target the rebuild is not amortized. In-order access can get slower than plain `GetRef`; random order may or may not gain. Keep `GetRef` unless you measure a win.
> - The result depends on your target count, reuse, access order and downstream work. Measure your own distribution before adopting it.
>
> **Rules**
> - The projection is a copy. Rebuild it after every write to the projected component and before the read loop, and never keep it across frames.
> - Project only what the loop reads (here `Position`), not whole entities.
> - Use it for a small, dense target set indexed by an int you already own. Not for a one-off lookup. `Get` throws for a dead entity, as `GetRef` does.
> - Experiment: `dotnet run -c Release --project tools/perf/FrifloGameScenarios.Perf -- --leader-projection` (add `--smoke` for a short run). It compares sequential, shuffled and skewed assignments at several reuse levels, and checks the projection against the `GetRef` path for the first few updated frames of each configuration.

---

## Next

- Full API signatures → [api.md](api.md)
- Benchmark comparisons → [comparison.md](comparison.md)
- Runnable multiplayer demo → [samples/BulletLockstep.Demo/](../samples/BulletLockstep.Demo/)
