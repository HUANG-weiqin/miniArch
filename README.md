# MiniArch

The C# ECS with **built-in frame-synchronized multiplayer**: deterministic frame deltas, replay, in-place rollback and binary snapshots.

> **Constraint:** Components must be `unmanaged` value types (no `string`, no reference-type fields). This is a deliberate trade-off for zero-GC, cache-line-friendly flat storage.

---

## Quick Start

```shell
dotnet new console
dotnet add package MiniArch
```

```csharp
using MiniArch;
using MiniArch.Core;

var world = new World();
var entity = world.Create(new Position(0, 0), new Velocity(1, 2));

// Chunk iteration — the fast path
var query = world.Query(new QueryDescription().With<Position>());
foreach (var chunk in query.GetChunks())
{
    var positions = chunk.GetSpan<Position>();
    for (int i = 0; i < positions.Length; i++)
        positions[i] = new Position(positions[i].X + 1, positions[i].Y + 1);
}

// CommandStream — deferred mutation
var stream = new CommandStream(world);
stream.Set(entity, new Position(10, 20));
stream.Submit();

Console.WriteLine(world.Get<Position>(entity)); // Position { X = 10, Y = 20 }

// Type declarations (must appear after top-level statements)
readonly record struct Position(float X, float Y);
readonly record struct Velocity(float X, float Y);
```

---

## Features

- **Archetype ECS** — `World` / `Entity` / `QueryDescription` with chunk-level iteration
- **Change Tracking** — Snapshot/Diff pull-event watches: `World.Watch<TComponent, TValue, THandler>(QueryDescription? query = null)` reports value changes (the handler projects `TValue` from `TComponent`; use `TValue = TComponent` to watch the whole component), and `World.Watch<THandler>(QueryDescription filter)` reports entities entering or exiting a filter → [examples §4/§4b](docs/examples.md#4-change-tracking-watch-pull-event-api)
- **CommandStream** — deferred mutation recording, applied with `Submit()` and captured as a `FrameDelta` for replay
- **FrameDelta + Replay** — record self-contained deltas, replay on any world with deterministic ID validation
- **CaptureState/RestoreState** — zero-alloc in-place rollback (GGPO-style at 60 fps); after warm-up a capture → simulate → restore → re-create cycle still allocates nothing, and the restored world's canonical content matches a never-rolled-back world. Capture rejects outstanding real-id reservations; after restore, `Clear()` discards an old recorded `CommandStream` frame before that stream is reused → [contract](docs/api.md#contract-commandstream-frames-across-capturestate-and-restorestate)
- **WorldSnapshot** — binary world serialize/deserialize for replays and netcode; the canonical payload and `CanonicalChecksum()` describe non-empty archetypes only, so archetypes left empty by `Destroy` or by a rollback do not change the bytes (older v5 files that still contain them load, and re-saving normalizes them away)
- **Replica catch-up** — `WorldSnapshot.SaveCheckpoint` / `LoadCheckpoint` preserve physical query order as well as the allocator. Load a new replica, replay the missing frames and run your systems before switching. [Contract](docs/api.md#catching-up-a-replica) · Try `dotnet run -c Release --project samples/BulletLockstep.Demo -- 10 4 500`.
- **Flat entities** — `Destroy(Entity)` affects only that entity; `Clone(Entity)` copies only its components. Ordinary `Entity` references in components remain supported. [Hierarchy removal and migration →](.knowledge/kb-hierarchy-runtime.md)
- **Parallel iteration** — `ForEachChunkParallel` with cached delegates or struct-generic `IChunkForEach` (allocation-free after warmup; struct calls are JIT-devirtualised)
- **World diagnostics** — `WorldDiff.Compare()` for lockstep divergence pinpointing, `WorldValidator.Validate()` for structural integrity, `EntityDump.Describe()` for per-entity state, `WorldDigest.Compute()` for per-domain checksum narrowing (`MiniArch.Diagnostics` namespace)

  ```csharp
  using MiniArch.Diagnostics;

  var diff = WorldDiff.Compare(worldA, worldB);               // two-world comparison
  var report = EntityDump.Describe(world, entity);            // inspect one entity
  var ok = WorldValidator.Validate(world).IsValid;            // check structural integrity
  var digest = WorldDigest.Compute(world);                    // per-domain checksums
  ```
- **Zero GC** — no collections in steady-state simulation across all game scenarios

[Full example catalogue →](docs/examples.md)

---

## Performance

Cross-ECS measurements (MiniArch vs Friflo vs Arch, 15 game scenarios) are recorded with their harness, date, library versions and environment in [kb-ecs-comparison](.knowledge/kb-ecs-comparison.md). Each library leads in some scenarios; MiniArch is not ahead across the board, and its one weakness that holds across two 2026-12-06 rounds is cross-entity lookup (S12); archetype switching (S8) is at parity. [Benchmark overview →](docs/comparison.md)

---

## When to Use MiniArch

| Your scenario | Recommendation |
|---|---|
| Lockstep multiplayer game | ✅ Native FrameDelta + Replay |
| State sync + rollback | ✅ CaptureState/RestoreState + World.Clone |
| Zero-GC steady-state | ✅ 0/0/0 collections |
| Cross-entity-lookup workloads | ⚠️ Friflo ahead in S12 ([measurements](.knowledge/kb-ecs-comparison.md)); archetype switching (S8) at parity |
| Debugging state divergence | ✅ WorldDiff, WorldDigest, WorldValidator |

---

## Documentation

| Resource | Link |
|---|---|
| API Reference | [docs/api.md](docs/api.md) |
| Examples & Patterns | [docs/examples.md](docs/examples.md) |
| World Diagnostics | [`.knowledge/kb-ecs-diagnostics.md`](.knowledge/kb-ecs-diagnostics.md) |
| Benchmarks vs Other ECS | [docs/comparison.md](docs/comparison.md) |
| Full Multiplayer Demo | [samples/BulletLockstep.Demo/](samples/BulletLockstep.Demo/) |

---

## License

[MIT](LICENSE)
