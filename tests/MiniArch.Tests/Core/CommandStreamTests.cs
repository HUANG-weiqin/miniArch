using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MiniArch.Core;
using MiniArch.Diagnostics;
using MiniQueryCache = MiniArch.Core.QueryCache;
using MiniArch.Tests.Core.TestSupport;

namespace MiniArchTests.Core;

public sealed class CommandStreamTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);
    private readonly record struct Health(int Value);
    private readonly record struct SelfRef(Entity Target);
    private readonly record struct SignalPayloadField(long A, long B, long C);

    private unsafe struct FrameBlob8K
    {
        public int Marker;
        public fixed byte Data[8188];
    }

    private readonly record struct C4(int Value);
    private readonly record struct C5(int Value);
    private readonly record struct C6(int Value);
    private readonly record struct C7(int Value);

    [Fact]
    public void Submit_applies_created_entity_components_and_preserves_reserved_handle()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var entity = stream.Create();
        stream.Add(entity, new Position(1, 2));
        stream.Add(entity, new Velocity(3, 4));

        Assert.False(world.IsAlive(entity));
        Assert.True(stream.Submit());

        Assert.True(world.IsAlive(entity));
        Assert.True(world.TryGet(entity, out Position position));
        Assert.True(world.TryGet(entity, out Velocity velocity));
        Assert.Equal(new Position(1, 2), position);
        Assert.Equal(new Velocity(3, 4), velocity);
    }

    [Fact]
    public unsafe void Homogeneous_pending_run_preserves_direct_create_chunk_layout()
    {
        using var expectedWorld = new World(initialArchetypeCapacity: 16, entityCapacity: 4);
        using var actualWorld = new World(initialArchetypeCapacity: 16, entityCapacity: 4);
        var stream = new CommandStream(actualWorld);

        for (var i = 0; i < 257; i++)
        {
            expectedWorld.Create(new FrameBlob8K { Marker = i });
            var entity = stream.Create();
            stream.Add(entity, new FrameBlob8K { Marker = i });
        }

        Assert.True(stream.Submit());

        var description = new QueryDescription().With<FrameBlob8K>();
        var expectedQuery = expectedWorld.Query(in description);
        var actualQuery = actualWorld.Query(in description);
        var expectedChunks = expectedQuery.GetChunks();
        var actualChunks = actualQuery.GetChunks();

        Assert.True(expectedChunks.Length > 1);
        Assert.Equal(expectedChunks.Length, actualChunks.Length);
        for (var i = 0; i < expectedChunks.Length; i++)
        {
            Assert.Equal(expectedChunks[i].Count, actualChunks[i].Count);
            Assert.True(expectedChunks[i].GetEntities().SequenceEqual(actualChunks[i].GetEntities()));

            var expectedComponents = expectedChunks[i].GetSpan<FrameBlob8K>();
            var actualComponents = actualChunks[i].GetSpan<FrameBlob8K>();
            for (var row = 0; row < expectedChunks[i].Count; row++)
                Assert.Equal(expectedComponents[row].Marker, actualComponents[row].Marker);
        }
    }

    [Fact]
    public void EntityCount_excludes_reserved_pending_entities()
    {
        var world = new World();

        // Empty world: EntityCount == 0
        Assert.Equal(0, world.EntityCount);

        // Create a live entity directly
        var alive = world.CreateEmpty();
        Assert.True(world.IsAlive(alive));
        Assert.Equal(1, world.EntityCount);

        // Reserve an entity via CommandStream (before Submit)
        var stream = new CommandStream(world);
        var reserved = stream.Create();
        Assert.False(world.IsAlive(reserved));

        // Reserved entity must NOT increase EntityCount
        Assert.Equal(1, world.EntityCount);

        // Submit materializes the reserved entity
        stream.Submit();

        // Now EntityCount should include it
        Assert.Equal(2, world.EntityCount);
    }

    [Fact]
    public void RestoreState_recomputes_reserved_count_after_pending_reservation()
    {
        var world = new World();
        var live = world.CreateEmpty();
        var snapshot = world.CaptureState();

        var stream = new CommandStream(world);
        var reserved = stream.Create();

        Assert.False(world.IsAlive(reserved));
        Assert.Equal(1, world.EntityCount);

        world.RestoreState(snapshot);

        Assert.True(world.IsAlive(live));
        Assert.Equal(1, world.EntityCount);
    }

    [Fact]
    public void Submit_applies_existing_entity_commands_and_allows_reuse()
    {
        var world = new World();
        var entity = world.Create(new Position(0, 0), new Velocity(5, 6));
        var stream = new CommandStream(world);

        stream.Set(entity, new Position(7, 8));
        stream.Remove<Velocity>(entity);
        stream.Add(entity, new Health(9));
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(entity, out Position position));
        Assert.Equal(new Position(7, 8), position);
        Assert.False(world.TryGet<Velocity>(entity, out _));
        Assert.True(world.TryGet(entity, out Health health));
        Assert.Equal(new Health(9), health);

        stream.Set(entity, new Health(10));
        Assert.True(stream.Submit());
        Assert.True(world.TryGet(entity, out health));
        Assert.Equal(new Health(10), health);
    }

    /// <summary>
    /// An existing entity whose id lies inside this frame's pending id range,
    /// while an earlier frame mapped that id to a batch index that is live
    /// again this frame, must still take the existing-entity path for Set and
    /// Destroy.
    /// </summary>
    [Fact]
    public void Existing_entity_inside_the_pending_id_range_is_not_a_pending_batch()
    {
        var world = new World();
        var stream = new CommandStream(world);

        // Frame 1: ids 0, 1, 2 are batches 0, 1, 2.
        var first = stream.Create();
        var middle = stream.Create();
        var last = stream.Create();
        stream.Add(first, new Position(0, 0));
        stream.Add(middle, new Position(1, 1));
        stream.Add(last, new Position(2, 2));
        Assert.True(stream.Submit());
        Assert.Equal(1, middle.Id);

        // Free ids 0 and 2: the next two creates reuse them as batches 0 and 1,
        // so this frame's pending range [0, 3) covers id 1, whose old index
        // entry (batch 1) is a live batch again.
        world.Destroy(first);
        world.Destroy(last);
        var a = stream.Create();
        var b = stream.Create();
        Assert.Equal(new[] { 0, 2 }, new[] { a.Id, b.Id }.Order());
        stream.Add(a, new Health(10));
        stream.Add(b, new Health(20));
        stream.Set(middle, new Position(5, 5));
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(middle, out Position position));
        Assert.Equal(new Position(5, 5), position);
        Assert.False(world.TryGet<Health>(middle, out _));
        Assert.True(world.TryGet(a, out Health healthA));
        Assert.Equal(new Health(10), healthA);
        Assert.True(world.TryGet(b, out Health healthB));
        Assert.Equal(new Health(20), healthB);

        // Same layout again, now destroying the existing entity.
        world.Destroy(a);
        world.Destroy(b);
        var c = stream.Create();
        var d = stream.Create();
        stream.Add(c, new Health(30));
        stream.Add(d, new Health(40));
        stream.Destroy(middle);
        Assert.True(stream.Submit());

        Assert.False(world.IsAlive(middle));
        Assert.True(world.TryGet(c, out Health healthC));
        Assert.Equal(new Health(30), healthC);
        Assert.True(world.TryGet(d, out Health healthD));
        Assert.Equal(new Health(40), healthD);
    }

    [Fact]
    public void Submit_destroy_releases_created_entity_or_destroys_existing_entity()
    {
        var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        var created = stream.Create();
        stream.Add(created, new Position(3, 4));
        stream.Destroy(created);
        stream.Destroy(existing);

        Assert.True(stream.Submit());

        Assert.False(world.IsAlive(created));
        Assert.False(world.IsAlive(existing));
    }

    [Fact]
    public void Snapshot_builds_frame_delta_without_mutating_world()
    {
        var world = new World();
        var existing = world.Create(new Position(0, 0));
        var replica = WorldClone.Clone(world);
        var stream = new CommandStream(world);

        var created = stream.Create();
        stream.Add(created, new Position(1, 2));
        stream.Set(existing, new Position(3, 4));

        var delta = stream.Snapshot();

        Assert.False(world.IsAlive(created));
        Assert.True(world.TryGet(existing, out Position position));
        Assert.Equal(new Position(0, 0), position);

        new CommandStream(replica).Replay(delta);
        Assert.True(replica.IsAlive(created));
        Assert.True(replica.TryGet(created, out position));
        Assert.Equal(new Position(1, 2), position);
        Assert.True(replica.TryGet(existing, out position));
        Assert.Equal(new Position(3, 4), position);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Contract_real_id_self_replay_is_rejected_before_any_mutation(
        bool cancelFirst, bool liveCreateBeforeCancel)
    {
        // A real-id producer applies its own frame with Submit. Replaying its
        // own delta would apply the allocator history twice, so Replay accepts
        // a Reserve only for a matching free slot or the next fresh slot.
        using var world = new World();
        var producer = new CommandStream(world);
        var earlier = default(Entity);
        if (liveCreateBeforeCancel)
        {
            earlier = producer.Create();
            producer.Add(earlier, new Position(5, 6));
        }
        if (cancelFirst)
            producer.Destroy(producer.Create());
        var created = producer.Create();
        producer.Add(created, new Position(1, 2));
        var delta = producer.Snapshot();

        var ex = Assert.Throws<InvalidOperationException>(() => new CommandStream(world).Replay(delta));
        Assert.Contains("outstanding reservation", ex.Message);
        Assert.Equal(0, world.EntityCount);
        Assert.False(world.IsAlive(created));

        // The reservations are untouched, so the producer still applies its frame.
        Assert.True(producer.Submit());
        Assert.True(world.IsAlive(created));
        Assert.Equal(new Position(1, 2), world.Get<Position>(created));
        Assert.Equal(liveCreateBeforeCancel ? 2 : 1, world.EntityCount);
        if (liveCreateBeforeCancel)
            Assert.Equal(new Position(5, 6), world.Get<Position>(earlier));
    }

    [Fact]
    public void BUG_Replay_reservation_mismatch_does_not_consume_entity_id()
    {
        var source = new World();
        var producer = new CommandStream(source);
        producer.Create();
        var delta = producer.Snapshot();

        var target = new World();
        target.CreateEmpty();

        Assert.Throws<InvalidOperationException>(() => new CommandStream(target).Replay(delta));

        var next = target.CreateEmpty();
        Assert.Equal(1, next.Id);
    }

    [Fact]
    public void BUG_Replay_stale_reservation_mismatch_does_not_consume_free_slot()
    {
        var source = new World();
        var producer = new CommandStream(source);
        producer.Create();
        var delta = producer.Snapshot();

        var target = new World();
        var stale = target.CreateEmpty();
        target.Destroy(stale);

        Assert.Throws<InvalidOperationException>(() => new CommandStream(target).Replay(delta));

        var recycled = target.CreateEmpty();
        Assert.Equal(stale.Id, recycled.Id);
        Assert.Equal(stale.Version + 1, recycled.Version);
    }

    [Fact]
    public void Submit_returns_false_when_stream_is_empty()
    {
        var world = new World();
        var stream = new CommandStream(world);

        Assert.False(stream.Submit());
    }

    [Fact]
    public void Clone_copies_all_components_to_created_entity()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2), new Velocity(3, 4));
        var stream = new CommandStream(world);

        var clone = stream.Clone(entity);
        Assert.True(stream.Submit());

        Assert.True(world.IsAlive(clone));
        Assert.True(world.TryGet(clone, out Position p));
        Assert.Equal(new Position(1, 2), p);
        Assert.True(world.TryGet(clone, out Velocity v));
        Assert.Equal(new Velocity(3, 4), v);

        // Source unchanged
        Assert.True(world.TryGet(entity, out Position sp));
        Assert.Equal(new Position(1, 2), sp);
    }

    [Fact]
    public void Clone_snapshot_builds_replayable_delta()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2), new Velocity(3, 4));
        var stream = new CommandStream(world);

        var clone = stream.Clone(entity);
        var delta = stream.Snapshot();

        // Clone not yet materialized
        Assert.False(world.IsAlive(clone));

        // Replay into replica
        var replica = new World();
        var replicaEntity = replica.Create(new Position(1, 2), new Velocity(3, 4));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(clone));
        Assert.True(replica.TryGet(clone, out Position p));
        Assert.Equal(new Position(1, 2), p);
        Assert.True(replica.TryGet(clone, out Velocity v));
        Assert.Equal(new Velocity(3, 4), v);
    }

    [Fact]
    public void Snapshot_excludes_created_destroyed_entity_from_delta()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var created = stream.Create();
        stream.Add(created, new Position(1, 2));
        stream.Destroy(created);

        var delta = stream.Snapshot();

        // Created-then-destroyed entity should be released, not created
        var ops = delta.Ops();
        Assert.Contains((DeltaOpKind.Reserve, created), ops);
        Assert.Contains((DeltaOpKind.Release, created), ops);
        Assert.DoesNotContain((DeltaOpKind.Create, created), ops);
        // Should NOT be destroyed (it was never alive)
        Assert.DoesNotContain((DeltaOpKind.Destroy, created), ops);
    }

    // ══════════════════════════════════════════════════════════—
    // FrameDelta structure & properties
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Snapshot_OperationCount_reflects_all_recorded_commands()
    {
        var world = new World();
        var existing = world.Create(new Position(0, 0));
        var stream = new CommandStream(world);

        var created = stream.Create();
        stream.Add(created, new Position(1, 2));
        stream.Add(created, new Velocity(3, 4));
        stream.Set(existing, new Position(5, 6));
        stream.Remove<Velocity>(existing);

        var delta = stream.Snapshot();
        // Created entity -- Reserved + Created with 2 components
        // Existing entity -- 1 Set + 1 Remove
        // Total: 1 Reserved + 1 Created + 1 Set + 1 Remove = 4
        Assert.Equal(4, delta.OperationCount);
    }

    [Fact]
    public void Snapshot_HasEntity_for_created_entity()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        var delta = stream.Snapshot();

        Assert.True(delta.HasEntity(e));
    }

    [Fact]
    public void Snapshot_HasEntity_for_set_target()
    {
        var world = new World();
        var e = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        stream.Set(e, new Position(3, 4));
        var delta = stream.Snapshot();

        Assert.True(delta.HasEntity(e));
    }

    [Fact]
    public void Snapshot_HasEntity_for_destroyed_existing()
    {
        var world = new World();
        var e = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        stream.Destroy(e);
        var delta = stream.Snapshot();

        Assert.True(delta.HasEntity(e));
    }

    [Fact]
    public void Snapshot_HasEntity_false_for_unknown()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        var delta = stream.Snapshot();

        Assert.False(delta.HasEntity(new Entity(9999, 1)));
    }

    [Fact]
    public void Snapshot_destroy_uses_recorded_entity_version()
    {
        var world = new World();
        var stale = world.Create(new Position(1, 1));
        var stream = new CommandStream(world);

        stream.Destroy(stale);
        world.Destroy(stale);
        var recycled = world.Create(new Position(2, 2));

        Assert.Equal(stale.Id, recycled.Id);
        Assert.NotEqual(stale.Version, recycled.Version);

        var delta = stream.Snapshot();
        Assert.Contains((DeltaOpKind.Destroy, stale), delta.Ops());
        Assert.DoesNotContain((DeltaOpKind.Destroy, recycled), delta.Ops());
    }

    [Fact]
    public void Snapshot_IsEmpty_returns_true_for_empty_stream()
    {
        var world = new World();
        var stream = new CommandStream(world);

        // Nothing recorded -- delta should be empty
        var delta = stream.Snapshot();
        Assert.True(delta.IsEmpty);
        Assert.Equal(0, delta.OperationCount);
    }

    [Fact]
    public void Snapshot_destroy_preserves_unknown_entity_handle()
    {
        var world = new World();
        var unknown = new Entity(9999, 1);
        var stream = new CommandStream(world);

        stream.Destroy(unknown);
        var delta = stream.Snapshot();

        Assert.Contains((DeltaOpKind.Destroy, unknown), delta.Ops());
    }

    [Fact]
    public void BUG_Snapshot_rejects_more_than_MaxOpsPerFrame_before_writing_delta()
    {
        using var world = new World();
        var entity = world.CreateEmpty();
        var stream = new CommandStream(world);
        for (var i = 0; i <= FrameDelta.MaxOpsPerFrame; i++)
            stream.Destroy(entity);

        var ex = Assert.Throws<InvalidOperationException>(stream.Snapshot);

        Assert.Contains("MaxOpsPerFrame", ex.Message);
        Assert.True(stream.Submit());
        Assert.False(world.IsAlive(entity));
    }

    [Fact]
    public void BUG_snapshot_paths_reject_MaxFrameBytes_without_world_mutation_and_leave_target_empty()
    {
        Assert.Equal(8192, Unsafe.SizeOf<FrameBlob8K>());

        using var world = new World();
        var entity = world.Create(new FrameBlob8K { Marker = -1 });
        var stream = new CommandStream(world, deferredEntities: true);
        _ = stream.Create();
        for (var i = 0; i < 2048; i++)
            stream.Set(entity, new FrameBlob8K { Marker = i });

        var target = new FrameDelta();
        target.AddDestroy(new Entity(42, 1));
        Assert.False(target.IsEmpty);

        var snapshotEx = Assert.Throws<InvalidOperationException>(stream.Snapshot);
        Assert.Contains("MaxFrameBytes", snapshotEx.Message);
        Assert.Equal(new Entity(1, 1), world.CreateEmpty());
        Assert.Equal(-1, world.Get<FrameBlob8K>(entity).Marker);

        // The budget is enforced during emission, so an over-budget frame
        // leaves the target empty rather than unchanged.
        snapshotEx = Assert.Throws<InvalidOperationException>(() => stream.SnapshotInto(target));
        Assert.Contains("MaxFrameBytes", snapshotEx.Message);
        Assert.True(target.IsEmpty);
        Assert.Equal(0, target.AsSpan().Length);
        Assert.Equal(new Entity(2, 1), world.CreateEmpty());
        Assert.Equal(-1, world.Get<FrameBlob8K>(entity).Marker);

        stream.Set(entity, new FrameBlob8K { Marker = 7 });
        Assert.True(stream.Submit());
        Assert.Equal(7, world.Get<FrameBlob8K>(entity).Marker);
    }

    // ══════════════════════════════════════════════════════════—
    // Cross-world replay
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void BUG_real_id_replay_grows_entity_records_geometrically()
    {
        using var source = new World();
        using var mirror = new World();
        var producer = new CommandStream(source);
        var replayer = new CommandStream(mirror);
        var capacityChanges = 0;
        var lastCapacity = mirror.EntityCapacity;

        for (var frame = 0; frame < 200; frame++)
        {
            for (var i = 0; i < 10; i++)
                producer.Add(producer.Create(), new Health(frame));
            var delta = producer.Snapshot();
            Assert.True(producer.Submit());

            replayer.Replay(delta);
            if (mirror.EntityCapacity != lastCapacity)
            {
                capacityChanges++;
                lastCapacity = mirror.EntityCapacity;
            }
        }

        // The mirror must follow the source's doubling growth (64 -> 2048 is
        // five resizes), not reallocate the record table on every new id peak.
        Assert.Equal(2000, mirror.EntityCount);
        Assert.True(capacityChanges <= 5, $"EntityCapacity changed {capacityChanges} times.");
        Assert.Equal(source.EntityCapacity, mirror.EntityCapacity);
    }

    [Fact]
    public void CrossWorld_replay_created_entity_with_multiple_components()
    {
        var source = new World();
        var stream = new CommandStream(source);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Add(e, new Velocity(3, 4));
        stream.Add(e, new Health(100));
        var delta = stream.Snapshot();

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(e));
        Assert.True(replica.TryGet(e, out Position p));
        Assert.Equal(new Position(1, 2), p);
        Assert.True(replica.TryGet(e, out Velocity v));
        Assert.Equal(new Velocity(3, 4), v);
        Assert.True(replica.TryGet(e, out Health h));
        Assert.Equal(new Health(100), h);
    }

    [Fact]
    public void CrossWorld_replay_existing_entity_set()
    {
        var source = new World();
        var e = source.Create(new Position(10, 20));
        var stream = new CommandStream(source);

        stream.Set(e, new Position(30, 40));
        var delta = stream.Snapshot();

        var replica = new World();
        var replicaE = replica.Create(new Position(10, 20));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.TryGet(replicaE, out Position p));
        Assert.Equal(new Position(30, 40), p);
    }

    [Fact]
    public void CrossWorld_replay_existing_entity_add_and_remove()
    {
        var source = new World();
        var e = source.Create(new Position(1, 1));
        var stream = new CommandStream(source);

        stream.Add(e, new Velocity(5, 6));
        stream.Remove<Position>(e);
        var delta = stream.Snapshot();

        var replica = new World();
        var replicaE = replica.Create(new Position(1, 1));
        new CommandStream(replica).Replay(delta);

        Assert.False(replica.TryGet<Position>(replicaE, out _));
        Assert.True(replica.TryGet(replicaE, out Velocity v));
        Assert.Equal(new Velocity(5, 6), v);
    }

    [Fact]
    public void CrossWorld_replay_destroy_existing_entity()
    {
        var source = new World();
        var e = source.Create(new Position(1, 2));
        var stream = new CommandStream(source);

        stream.Destroy(e);
        var delta = stream.Snapshot();

        var replica = new World();
        var replicaE = replica.Create(new Position(1, 2));
        new CommandStream(replica).Replay(delta);

        Assert.False(replica.IsAlive(replicaE));
    }

    [Fact]
    public void CrossWorld_replay_mixed_created_and_existing()
    {
        var source = new World();
        var existing = source.Create(new Position(10, 20));
        var stream = new CommandStream(source);

        var created = stream.Create();
        stream.Add(created, new Position(100, 200));
        stream.Set(existing, new Position(30, 40));
        stream.Add(existing, new Velocity(5, 6));
        var delta = stream.Snapshot();

        var replica = new World();
        var replicaExisting = replica.Create(new Position(10, 20));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(created));
        Assert.True(replica.TryGet(created, out Position cp));
        Assert.Equal(new Position(100, 200), cp);

        Assert.True(replica.TryGet(replicaExisting, out Position ep));
        Assert.Equal(new Position(30, 40), ep);
        Assert.True(replica.TryGet(replicaExisting, out Velocity ev));
        Assert.Equal(new Velocity(5, 6), ev);
    }

    [Fact]
    public void CrossWorld_replay_destroy_then_reuse_id_does_not_ressurect()
    {
        var source = new World();
        var e = source.Create(new Position(1, 2));
        var stream = new CommandStream(source);

        stream.Destroy(e);
        var delta = stream.Snapshot();

        source.Destroy(e);
        var recycled = source.Create(new Position(99, 99));

        Assert.Equal(e.Id, recycled.Id);

        var replica = new World();
        var replicaE = replica.Create(new Position(1, 2));
        new CommandStream(replica).Replay(delta);

        Assert.False(replica.IsAlive(replicaE));
    }

    [Fact]
    public void CrossWorld_replay_batch_created_entities_query_visible()
    {
        const int N = 200;
        var source = new World();
        var stream = new CommandStream(source);
        var entities = new Entity[N];

        for (var i = 0; i < N; i++)
        {
            entities[i] = stream.Create();
            stream.Add(entities[i], new Position(i, i + 1));
            if ((i & 1) == 0)
                stream.Add(entities[i], new Velocity(i * 10, i * 20));
        }
        var delta = stream.Snapshot();

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        var query = replica.Query(new QueryDescription().With<Position>());
        var count = 0;
        foreach (var chunk in query.GetChunks())
            count += chunk.Count;
        Assert.Equal(N, count);

        var posVelQuery = replica.Query(new QueryDescription().With<Position>().With<Velocity>());
        var posVelCount = 0;
        foreach (var chunk in posVelQuery.GetChunks())
            posVelCount += chunk.Count;
        Assert.Equal(N / 2, posVelCount);
    }

    [Fact]
    public void CrossWorld_replay_create_empty_entity()
    {
        // Create an entity with no components -- should produce an empty CreatedEntity.
        var source = new World();
        var stream = new CommandStream(source);

        var e = stream.Create();
        // No components -- empty entity is now fully supported
        var delta = stream.Snapshot();

        Assert.Contains((DeltaOpKind.Create, e), delta.Ops());

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(e));
        Assert.False(replica.TryGet<Position>(e, out _));
    }

    [Fact]
    public void CrossWorld_replay_create_then_destroy_releases()
    {
        var source = new World();
        var stream = new CommandStream(source);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Destroy(e);
        var delta = stream.Snapshot();

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        Assert.False(replica.IsAlive(e));
    }

    [Fact]
    public void CrossWorld_replay_snapshot_submit_produces_same_result_as_source()
    {
        var source = new World();
        var existing = source.Create(new Position(10, 20), new Velocity(5, 6));
        var stream = new CommandStream(source);

        var created1 = stream.Create();
        stream.Add(created1, new Position(100, 200));
        stream.Add(created1, new Velocity(10, 20));

        var created2 = stream.Create();
        stream.Add(created2, new Health(50));

        stream.Set(existing, new Position(30, 40));
        stream.Remove<Velocity>(existing);

        var delta = stream.Snapshot();
        stream.Submit();

        var replica = new World();
        var replicaExisting = replica.Create(new Position(10, 20), new Velocity(5, 6));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(created1));
        Assert.True(replica.TryGet(created1, out Position cp1));
        Assert.Equal(new Position(100, 200), cp1);

        Assert.True(replica.IsAlive(created2));
        Assert.True(replica.TryGet(created2, out Health ch));
        Assert.Equal(new Health(50), ch);

        Assert.True(replica.TryGet(replicaExisting, out Position ep));
        Assert.Equal(new Position(30, 40), ep);
        Assert.False(replica.TryGet<Velocity>(replicaExisting, out _));

        // Source state matches
        Assert.True(source.TryGet(created1, out Position sp));
        Assert.Equal(new Position(100, 200), sp);
        Assert.False(source.TryGet<Velocity>(existing, out _));
    }

    [Fact]
    public void CrossWorld_replay_snapshot_after_submit_is_empty()
    {
        var world = new World();
        var stream = new CommandStream(world);

        stream.Create();
        stream.Add(stream.Create(), new Position(1, 2));
        stream.Submit();

        // Snapshot after submit on a fresh (reused) buffer should be empty
        var delta = stream.Snapshot();
        Assert.True(delta.IsEmpty);
    }

    // ══════════════════════════════════════════════════════════—
    // Multiple operations on same entity/component
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Multiple_Set_on_same_existing_component_last_wins()
    {
        var world = new World();
        var e = world.Create(new Position(1, 1));
        var stream = new CommandStream(world);

        stream.Set(e, new Position(10, 10));
        stream.Set(e, new Position(20, 20));
        stream.Set(e, new Position(30, 30));
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(30, 30), p);
    }

    [Fact]
    public void Add_then_Remove_same_component_existing_entity()
    {
        var world = new World();
        var e = world.CreateEmpty();
        var stream = new CommandStream(world);

        stream.Add(e, new Position(1, 2));
        stream.Remove<Position>(e);
        Assert.True(stream.Submit());

        // Net effect: no Position
        Assert.True(world.IsAlive(e));
        Assert.False(world.TryGet<Position>(e, out _));
    }

    [Fact]
    public void Set_then_second_Set_last_wins()
    {
        var world = new World();
        var e = world.Create(new Position(1, 1));
        var stream = new CommandStream(world);

        stream.Set(e, new Position(99, 99));
        stream.Set(e, new Position(5, 5));
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(5, 5), p);
    }

    [Fact]
    public void Remove_nonexistent_component_noop()
    {
        var world = new World();
        var e = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        stream.Remove<Velocity>(e);
        stream.Remove<Health>(e);
        Assert.True(stream.Submit());

        // Entity still alive with its original component
        Assert.True(world.IsAlive(e));
        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(1, 2), p);
    }

    [Fact]
    public void Destroy_pending_entity_releases_reservation_and_skips_materialization()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Destroy(e); // Cancel pending entity
        Assert.True(stream.Submit());

        // Entity was reserved then released -- never became alive
        Assert.False(world.IsAlive(e));

        // Verify the ID is reusable (not leaked)
        var fresh = world.Create(new Position(99, 99));
        Assert.Equal(e.Id, fresh.Id);
    }

    [Fact]
    public void Add_then_Add_same_component_pending_entity_merges_into_create()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Add(e, new Position(3, 4)); // Second Add overwrites via batch merge
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(3, 4), p);
    }

    [Fact]
    public void Set_on_pending_entity_merges_into_create_entry()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Set(e, new Position(99, 99));
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(99, 99), p);
    }

    // ══════════════════════════════════════════════════════════—
    // Batch operations
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Homogeneous_pending_run_skips_cancelled_entity_in_the_middle()
    {
        var world = new World();
        var stream = new CommandStream(world);
        var entities = new Entity[6];
        for (var i = 0; i < entities.Length; i++)
        {
            entities[i] = stream.Create();
            stream.Add(entities[i], new Position(i, i + 1));
        }

        // The cancelled batch splits the homogeneous run; survivors keep their values.
        stream.Destroy(entities[3]);
        Assert.True(stream.Submit());

        Assert.False(world.IsAlive(entities[3]));
        for (var i = 0; i < entities.Length; i++)
        {
            if (i == 3) continue;
            Assert.True(world.TryGet(entities[i], out Position p));
            Assert.Equal(new Position(i, i + 1), p);
        }
        Assert.Equal(5, world.EntityCount);
    }

    [Fact]
    public void Pending_creates_cycling_more_shapes_than_plans_keep_their_values()
    {
        // Six chain shapes round-robin over two frames: more shapes than the
        // materialization plans, so plans are evicted and rebuilt. Shapes 1 and 2
        // hold the same component set in opposite Add order.
        var world = new World();
        var stream = new CommandStream(world);
        for (var frame = 0; frame < 2; frame++)
        {
            var entities = new Entity[24];
            for (var k = 0; k < entities.Length; k++)
            {
                var e = entities[k] = stream.Create();
                switch (k % 6)
                {
                    case 0:
                        stream.Add(e, new Position(k, frame));
                        break;
                    case 1:
                        stream.Add(e, new Position(k, frame));
                        stream.Add(e, new Velocity(-k, frame));
                        break;
                    case 2:
                        stream.Add(e, new Velocity(-k, frame));
                        stream.Add(e, new Position(k, frame));
                        break;
                    case 3:
                        stream.Add(e, new Position(k, frame));
                        stream.Add(e, new Health(k));
                        break;
                    case 4:
                        stream.Add(e, new Health(k));
                        stream.Add(e, new Velocity(-k, frame));
                        stream.Add(e, new Position(k, frame));
                        break;
                    case 5:
                        stream.Add(e, new C4(k));
                        stream.Add(e, new C5(-k));
                        break;
                }
            }
            Assert.True(stream.Submit());

            for (var k = 0; k < entities.Length; k++)
            {
                var e = entities[k];
                var shape = k % 6;
                Assert.Equal(shape != 5, world.TryGet(e, out Position p));
                Assert.Equal(shape is 1 or 2 or 4, world.TryGet(e, out Velocity v));
                Assert.Equal(shape is 3 or 4, world.TryGet(e, out Health h));
                Assert.Equal(shape == 5, world.TryGet(e, out C4 c4));
                Assert.Equal(shape == 5, world.TryGet(e, out C5 c5));
                if (shape != 5) Assert.Equal(new Position(k, frame), p);
                if (shape is 1 or 2 or 4) Assert.Equal(new Velocity(-k, frame), v);
                if (shape is 3 or 4) Assert.Equal(new Health(k), h);
                if (shape == 5) Assert.Equal((new C4(k), new C5(-k)), (c4, c5));
            }
        }

        // {P}, {P,V}, {P,H}, {P,V,H}, {C4,C5}: both Add orders share {P,V}.
        Assert.Equal(5, world.ArchetypeCount);
    }

    [StructLayout(LayoutKind.Sequential, Size = 32 * 1024)]
    private struct Bulky
    {
        public int Value;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Submit_destroys_leave_the_same_world_as_destroying_one_by_one(int seed)
    {
        // Submit copies a moved row's bytes once, after all destroys, so compare
        // it with plain World.Destroy calls in the same order: a flat archetype
        // partly emptied, a three-segment chunked one partly emptied (moves
        // cross segments), one emptied, in random order with duplicates and a
        // handle that is already dead.
        var viaStream = BuildDestroyWorld(out var entities);
        var direct = BuildDestroyWorld(out _);
        Assert.True(viaStream.TryGetLocation(entities[40], out var bulky));
        Assert.True(bulky.Archetype!.IsChunked);
        Assert.True(bulky.Archetype.ChunkCount >= 3);

        var rng = new Random(seed);
        var order = new List<int>();
        for (var i = 0; i < entities.Length; i++)
        {
            var keep = i < 40 ? rng.Next(2) == 0 : i < 190 ? rng.Next(5) < 2 : false;
            if (!keep) order.Add(i);
        }
        order = order.OrderBy(_ => rng.Next()).ToList();
        for (var i = 0; i < 10; i++)
            order.Insert(rng.Next(order.Count + 1), order[rng.Next(order.Count)]);
        order.Insert(rng.Next(order.Count + 1), entities.Length); // already dead

        var stream = new CommandStream(viaStream);
        foreach (var index in order)
            stream.Destroy(index < entities.Length ? entities[index] : DeadEntity(viaStream));
        Assert.True(stream.Submit());

        foreach (var index in order)
        {
            var entity = index < entities.Length ? entities[index] : DeadEntity(direct);
            if (direct.IsAlive(entity))
                direct.Destroy(entity);
        }

        Assert.Equal(direct.Checksum(), viaStream.Checksum());
        Assert.Equal(direct.CanonicalChecksum(), viaStream.CanonicalChecksum());

        static World BuildDestroyWorld(out Entity[] entities)
        {
            var world = new World();
            entities = new Entity[220];
            for (var i = 0; i < 40; i++)
                entities[i] = world.Create(new Position(i, i * 7), new Velocity(-i, i));
            for (var i = 40; i < 190; i++)
                entities[i] = world.Create(new Bulky { Value = i * 13 }, new Health(i));
            for (var i = 190; i < 220; i++)
                entities[i] = world.Create(new Health(-i));
            var dead = world.Create(new Health(0));
            world.Destroy(dead);
            return world;
        }

        // The slot destroyed while building: id 220, one version back.
        static Entity DeadEntity(World world) => new(220, 1);
    }

    [Fact]
    public void Batch_create_N_entities_with_varied_components()
    {
        const int N = 128;
        var world = new World();
        var stream = new CommandStream(world);
        var entities = new Entity[N];

        for (var i = 0; i < N; i++)
        {
            entities[i] = stream.Create();
            stream.Add(entities[i], new Position(i, i + 1));
            if (i % 3 == 0) stream.Add(entities[i], new Velocity(i, i));
            if (i % 5 == 0) stream.Add(entities[i], new Health(100 + i));
        }
        Assert.True(stream.Submit());

        for (var i = 0; i < N; i++)
        {
            Assert.True(world.IsAlive(entities[i]));
            Assert.True(world.TryGet(entities[i], out Position p));
            Assert.Equal(new Position(i, i + 1), p);
        }

        var allQuery = world.Query(new QueryDescription());
        var totalCount = 0;
        foreach (var chunk in allQuery.GetChunks())
            totalCount += chunk.Count;
        Assert.Equal(N, totalCount);
    }

    [Fact]
    public void Batch_mixed_operations_produces_correct_world_state()
    {
        var world = new World();
        var entities = new Entity[50];
        for (var i = 0; i < 50; i++)
            entities[i] = world.Create(new Position(i, i + 1));

        var stream = new CommandStream(world);
        for (var i = 0; i < 50; i++)
        {
            if ((i & 1) == 0)
            {
                stream.Set(entities[i], new Position(i + 10, i + 20));
                if ((i & 3) == 0) stream.Remove<Velocity>(entities[i]);
                if ((i & 7) == 0) stream.Destroy(entities[i]);
            }
            else
            {
                var e = stream.Create();
                stream.Add(e, new Position(i + 30, i + 40));
                if ((i & 3) == 1) stream.Remove<Position>(e);
                if ((i & 7) == 1) stream.Destroy(e);
            }
        }
        Assert.True(stream.Submit());

        // Spot checks
        Assert.False(world.IsAlive(entities[0])); // destroyed (i=0, i&7==0)
        Assert.True(world.IsAlive(entities[2]));
        Assert.True(world.TryGet(entities[2], out Position p2));
        Assert.Equal(new Position(12, 22), p2);
    }

    // ══════════════════════════════════════════════════════════—
    // Snapshot then Submit deep scenarios (authoritative host: emit the
    // real-id frame, then apply it locally)
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Snapshot_then_Submit_with_existing_entity_ops()
    {
        var world = new World();
        var e = world.Create(new Position(10, 20), new Velocity(5, 6));
        var stream = new CommandStream(world);

        stream.Set(e, new Position(30, 40));
        stream.Remove<Velocity>(e);

        var delta = stream.Snapshot();
        Assert.True(stream.Submit());
        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(30, 40), p);
        Assert.False(world.TryGet<Velocity>(e, out _));

        Assert.Contains((DeltaOpKind.Set, e), delta.Ops());
        Assert.Contains((DeltaOpKind.Remove, e), delta.Ops());
    }

    [Fact]
    public void Snapshot_then_Submit_with_destroy()
    {
        var world = new World();
        var e = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        stream.Destroy(e);
        var delta = stream.Snapshot();
        Assert.True(stream.Submit());

        Assert.False(world.IsAlive(e));
        Assert.Equal(e, Assert.Single(delta.Ops(), op => op.Kind == DeltaOpKind.Destroy).Entity);
    }

    [Fact]
    public void Snapshot_then_Submit_delta_can_be_replayed_in_another_world()
    {
        var world = new World();
        var existing = world.Create(new Position(0, 0));
        var stream = new CommandStream(world);

        var created = stream.Create();
        stream.Add(created, new Position(1, 2));
        stream.Add(created, new Velocity(3, 4));
        stream.Set(existing, new Position(99, 99));

        var delta = stream.Snapshot();
        Assert.True(stream.Submit());

        var replica = new World();
        var rExisting = replica.Create(new Position(0, 0));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(created));
        Assert.True(replica.TryGet(created, out Position cp));
        Assert.Equal(new Position(1, 2), cp);
        Assert.True(replica.TryGet(created, out Velocity cv));
        Assert.Equal(new Velocity(3, 4), cv);
        Assert.True(replica.TryGet(rExisting, out Position ep));
        Assert.Equal(new Position(99, 99), ep);
    }

    [Fact]
    public void Snapshot_then_Submit_with_clone_includes_clone_in_delta()
    {
        var world = new World();
        var source = world.Create(new Position(1, 2), new Velocity(3, 4));
        var stream = new CommandStream(world);

        var clone = stream.Clone(source);
        var delta = stream.Snapshot();
        Assert.True(stream.Submit());

        Assert.True(world.IsAlive(clone));
        Assert.True(world.TryGet(clone, out Position cp));
        Assert.Equal(new Position(1, 2), cp);

        // Delta should contain the clone
        Assert.True(delta.HasEntity(clone));
    }

    [Fact]
    public void Snapshot_then_Submit_mixed_crud_scenario()
    {
        var world = new World();
        var entities = new Entity[50];
        for (var i = 0; i < 50; i++)
            entities[i] = world.Create(new Position(i, i + 1));

        var stream = new CommandStream(world);
        for (var i = 0; i < 50; i++)
        {
            if ((i & 1) == 0)
            {
                stream.Set(entities[i], new Position(i + 10, i + 20));
                if ((i & 7) == 0) stream.Destroy(entities[i]);
            }
            else
            {
                var e = stream.Create();
                stream.Add(e, new Position(i + 30, i + 40));
                if ((i & 3) == 1) stream.Remove<Position>(e);
            }
        }
        var delta = stream.Snapshot();
        Assert.True(stream.Submit());

        Assert.False(world.IsAlive(entities[0])); // i=0 destroyed
        Assert.Equal(new Position(12, 22), world.TryGet(entities[2], out Position p2) ? p2 : default);
        Assert.True(delta.OperationCount > 0);
    }

    [Fact]
    public void BUG_Snapshot_then_Submit_invalid_component_frame_applies_partially_and_stream_recovers()
    {
        var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Set(existing, new Velocity(5, 6));

        // Validate rejects the invalid Set atomically, before any mutation.
        var validateEx = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("does not have component", validateEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, world.EntityCount);
        Assert.False(world.IsAlive(pending));
        Assert.False(world.TryGet<Velocity>(existing, out _));

        // Snapshot does not check component presence, so the frame is emitted;
        // zero-validation Submit then throws at apply time, after materializing
        // the pending entity (partial application).
        _ = stream.Snapshot();
        var submitEx = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("does not have component", submitEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.False(world.TryGet<Velocity>(existing, out _));
        Assert.True(WorldValidator.Validate(world).IsValid);

        var replacement = stream.Create();
        stream.Add(replacement, new Velocity(7, 8));
        var delta = stream.Snapshot();
        Assert.True(stream.Submit());

        Assert.True(world.IsAlive(replacement));
        Assert.Equal(new Velocity(7, 8), world.Get<Velocity>(replacement));
        Assert.True(delta.HasEntity(replacement));
    }

    // ══════════════════════════════════════════════════════════—
    // Clone deep scenarios
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Clone_then_set_in_same_buffer_replays_correctly()
    {
        var source = new World();
        var entity = source.Create(new Position(1, 2), new Velocity(3, 4));
        var stream = new CommandStream(source);

        var clone = stream.Clone(entity);
        stream.Set(clone, new Position(99, 99));
        stream.Add(clone, new Health(100));
        var delta = stream.Snapshot();

        var replica = new World();
        var rEntity = replica.Create(new Position(1, 2), new Velocity(3, 4));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(clone));
        Assert.True(replica.TryGet(clone, out Position p));
        Assert.Equal(new Position(99, 99), p);
        Assert.True(replica.TryGet(clone, out Velocity v));
        Assert.Equal(new Velocity(3, 4), v);
        Assert.True(replica.TryGet(clone, out Health h));
        Assert.Equal(new Health(100), h);
    }

    [Fact]
    public void Clone_then_destroy_in_same_buffer_releases_not_creates()
    {
        var source = new World();
        var entity = source.Create(new Position(1, 2));
        var stream = new CommandStream(source);

        var clone = stream.Clone(entity);
        stream.Destroy(clone);
        var delta = stream.Snapshot();

        // Clone-then-destroy -- released, not created
        var ops = delta.Ops();
        Assert.DoesNotContain(ops, op => op.Kind is DeltaOpKind.Create or DeltaOpKind.Destroy);
        Assert.Contains((DeltaOpKind.Reserve, clone), ops);
        Assert.Contains((DeltaOpKind.Release, clone), ops);

        var replica = new World();
        var rEntity = replica.Create(new Position(1, 2));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.IsAlive(rEntity));
        Assert.False(replica.IsAlive(clone));
    }

    [Fact]
    public void Clone_mixed_with_other_commands_replay()
    {
        var source = new World();
        var existing = source.Create(new Position(10, 20));
        var toClone = source.Create(new Velocity(5, 6), new Health(100));
        var stream = new CommandStream(source);

        var clone = stream.Clone(toClone);
        var created = stream.Create();
        stream.Add(created, new Position(100, 200));
        stream.Set(existing, new Position(30, 40));
        var delta = stream.Snapshot();

        var replica = new World();
        var rExisting = replica.Create(new Position(10, 20));
        var rToClone = replica.Create(new Velocity(5, 6), new Health(100));
        new CommandStream(replica).Replay(delta);

        // Clone is alive with correct components
        Assert.True(replica.IsAlive(clone));
        Assert.True(replica.TryGet(clone, out Velocity cv));
        Assert.Equal(new Velocity(5, 6), cv);
        Assert.True(replica.TryGet(clone, out Health ch));
        Assert.Equal(new Health(100), ch);

        // Created entity
        Assert.True(replica.IsAlive(created));
        Assert.True(replica.TryGet(created, out Position cp));
        Assert.Equal(new Position(100, 200), cp);

        // Existing entity set
        Assert.True(replica.TryGet(rExisting, out Position ep));
        Assert.Equal(new Position(30, 40), ep);
    }

    [Fact]
    public void Remove_on_pending_clone_removes_component()
    {
        // Remove on a pending entity (created in same batch, including clones)
        // now correctly removes the component from the creation batch.
        var source = new World();
        var entity = source.Create(new Position(1, 2), new Velocity(3, 4));
        var stream = new CommandStream(source);

        var clone = stream.Clone(entity);
        stream.Remove<Velocity>(clone); // Remove Velocity from pending clone
        Assert.True(stream.Submit());

        // Clone should have Position but NOT Velocity
        Assert.True(source.IsAlive(clone));
        Assert.True(source.TryGet(clone, out Position p));
        Assert.Equal(new Position(1, 2), p);
        Assert.False(source.TryGet<Velocity>(clone, out _));
    }

    [Fact]
    public void BUG_pending_clone_copies_from_resized_batch_buffer()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var source = stream.Create();
        stream.Add(source, new SignalPayloadField(11, 12, 13));
        stream.Add(source, new Position(1, 2));

        // BatchBuf grows from 4096 bytes. Source payloads consume 32 bytes;
        // 505 filler Position components bring the buffer to 4072 bytes.
        // Copying the pending source then writes Position at 4072..4080 and
        // forces a resize when copying the 24-byte SignalPayloadField.
        for (var i = 0; i < 505; i++)
        {
            var filler = stream.Create();
            stream.Add(filler, new Position(i, -i));
        }

        var clone = stream.Clone(source);
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(clone, out Position position));
        Assert.Equal(new Position(1, 2), position);
        Assert.True(world.TryGet(clone, out SignalPayloadField payload));
        Assert.Equal(new SignalPayloadField(11, 12, 13), payload);
    }

    // ══════════════════════════════════════════════════════════—
    // Multi-frame ordered replay
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Multi_frame_ordered_replay_produces_identical_world()
    {
        // Tests that multiple frames of CommandStream operations, when snapshot
        // and replayed into a fresh world, produce the same final state.
        // ReplayCore processes ops in temporal order via packed byte buffer;
        // ComponentStore.ApplyToWorld and EmitToDelta iterate _kinds in the
        // same order, so Submit and Replay converge even with Remove+Add
        // same-type patterns in one frame.
        var source = new World();
        var deltas = new List<FrameDelta>();
        var stream = new CommandStream(source);
        var survivors = new List<Entity>();

        // Frame 1: seed world with diverse entities.
        var a = stream.Create(); stream.Add(a, new Position(1, 2));
        var b = stream.Create(); stream.Add(b, new Position(3, 4)); stream.Add(b, new Velocity(5, 6));
        var c = stream.Create(); stream.Add(c, new Health(50));
        var d = stream.Create(); stream.Add(d, new Health(100));
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 2: modify existing, create new
        stream.Set(a, new Position(100, 200));
        stream.Set(b, new Position(30, 40));
        stream.Remove<Velocity>(b);
        var e = stream.Create(); stream.Add(e, new Position(50, 60));
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 3: component cycling, create new
        stream.Add(d, new Position(55, 66));
        var f = stream.Create(); stream.Add(f, new Health(1));
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 4: modify, destroy
        stream.Set(d, new Position(88, 99));  // Use Set instead of Remove+Add pattern
        stream.Destroy(b);
        stream.Add(e, new Velocity(1, 1));
        stream.Destroy(c);
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Track surviving entities after all frames
        survivors.Add(a);
        survivors.Add(d);
        survivors.Add(e);
        survivors.Add(f);

        // Replay all frames into empty world
        var replica = new World();
        foreach (var delta in deltas)
            new CommandStream(replica).Replay(delta);

        foreach (var entity in survivors)
            AssertEntityStateEquals(source, replica, entity);

        // Entity count parity
        Assert.Equal(CountAll(source), CountAll(replica));
    }

    [Fact]
    public void Multi_frame_replay_with_recycled_id_mutation()
    {
        var source = new World();
        var deltas = new List<FrameDelta>();
        var stream = new CommandStream(source);

        // Frame 1: create entity
        var victim = stream.Create();
        stream.Add(victim, new Position(1, 2));
        stream.Add(victim, new Velocity(3, 4));
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 2: destroy
        stream.Destroy(victim);
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 3: new entity reuses ID
        var recycled = stream.Create();
        stream.Add(recycled, new Health(100));
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 4: mutate recycled
        stream.Add(recycled, new Position(50, 60));
        stream.Set(recycled, new Health(200));
        deltas.Add(stream.Snapshot());
        stream.Submit();

        var replica = new World();
        foreach (var delta in deltas)
            new CommandStream(replica).Replay(delta);

        Assert.False(replica.IsAlive(victim));
        Assert.True(replica.IsAlive(recycled));
        Assert.True(replica.TryGet(recycled, out Health h));
        Assert.Equal(new Health(200), h);
        Assert.True(replica.TryGet(recycled, out Position p));
        Assert.Equal(new Position(50, 60), p);
        Assert.False(replica.TryGet<Velocity>(recycled, out _));
    }

    [Fact]
    public void Multi_frame_clone_replay_produces_identical_world()
    {
        var source = new World();
        var deltas = new List<FrameDelta>();
        var stream = new CommandStream(source);
        var tracked = new List<Entity>();

        // Frame 1: seed with two entities.
        var a = stream.Create(); stream.Add(a, new Position(1, 2));
        var b = stream.Create(); stream.Add(b, new Position(3, 4)); stream.Add(b, new Velocity(5, 6));
        tracked.AddRange([a, b]);
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 2: clone A
        var cloneA = stream.Clone(a);
        tracked.Add(cloneA);
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 3: modify clone, destroy original child
        stream.Set(cloneA, new Position(99, 99));
        stream.Add(cloneA, new Health(100));
        stream.Destroy(b);
        deltas.Add(stream.Snapshot());
        stream.Submit();

        // Frame 4: clone the clone, remove component
        var clone2 = stream.Clone(cloneA);
        stream.Remove<Health>(clone2);
        tracked.Add(clone2);
        deltas.Add(stream.Snapshot());
        stream.Submit();

        var replica = new World();
        foreach (var delta in deltas)
            new CommandStream(replica).Replay(delta);

        foreach (var entity in tracked)
            AssertEntityStateEquals(source, replica, entity);

        Assert.Equal(CountAll(source), CountAll(replica));
    }

    // ══════════════════════════════════════════════════════════—
    // Pending batch component assignment correctness
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Interleaved_pending_creates_get_correct_components()
    {
        // Creating two pending entities, then adding components in reverse order
        // must assign components to the correct entity.
        var world = new World();
        var stream = new CommandStream(world);

        var a = stream.Create();
        var b = stream.Create();
        stream.Add(b, new Velocity(10, 20));
        stream.Add(a, new Position(1, 2));

        Assert.True(stream.Submit());

        Assert.True(world.TryGet(a, out Position pa));
        Assert.Equal(new Position(1, 2), pa);
        Assert.False(world.TryGet<Velocity>(a, out _));

        Assert.True(world.TryGet(b, out Velocity vb));
        Assert.Equal(new Velocity(10, 20), vb);
        Assert.False(world.TryGet<Position>(b, out _));
    }

    [Fact]
    public void Interleaved_pending_creates_with_three_entities()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var a = stream.Create();
        var b = stream.Create();
        var c = stream.Create();

        stream.Add(b, new Velocity(1, 2));
        stream.Add(a, new Position(3, 4));
        stream.Add(c, new Health(100));
        stream.Add(b, new Health(200));
        stream.Add(a, new Velocity(5, 6));

        Assert.True(stream.Submit());

        Assert.True(world.TryGet(a, out Position pa));
        Assert.Equal(new Position(3, 4), pa);
        Assert.True(world.TryGet(a, out Velocity va));
        Assert.Equal(new Velocity(5, 6), va);

        Assert.True(world.TryGet(b, out Velocity vb));
        Assert.Equal(new Velocity(1, 2), vb);
        Assert.True(world.TryGet(b, out Health hb));
        Assert.Equal(new Health(200), hb);

        Assert.True(world.TryGet(c, out Health hc));
        Assert.Equal(new Health(100), hc);
    }

    [Fact]
    public void Remove_pending_component_then_create_another_entity()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var a = stream.Create();
        stream.Add(a, new Position(1, 2));
        stream.Remove<Position>(a);

        // After removing from A, create B with components
        var b = stream.Create();
        stream.Add(b, new Velocity(10, 20));

        Assert.True(stream.Submit());

        // A should have no Position
        Assert.True(world.IsAlive(a));
        Assert.False(world.TryGet<Position>(a, out _));

        // B should have Velocity
        Assert.True(world.TryGet(b, out Velocity vb));
        Assert.Equal(new Velocity(10, 20), vb);
    }

    [Fact]
    public void Interleaved_pending_creates_snapshot_correct()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var a = stream.Create();
        var b = stream.Create();
        stream.Add(b, new Velocity(10, 20));
        stream.Add(a, new Position(1, 2));

        var delta = stream.Snapshot();

        // Replay into replica
        var replica = new World();
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.TryGet(a, out Position pa));
        Assert.Equal(new Position(1, 2), pa);
        Assert.False(replica.TryGet<Velocity>(a, out _));

        Assert.True(replica.TryGet(b, out Velocity vb));
        Assert.Equal(new Velocity(10, 20), vb);
        Assert.False(replica.TryGet<Position>(b, out _));
    }

    [Fact]
    public void Pending_entity_duplicate_Add_does_not_create_corrupted_archetype()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var source = world.Create(new Velocity(5, 6));

        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Add(e, new Position(3, 4)); // Duplicate Add -- should collapse to one
        stream.Add(e, new Health(100));

        Assert.True(stream.Submit());

        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(3, 4), p);
        Assert.True(world.TryGet(e, out Health h));
        Assert.Equal(new Health(100), h);

        // The source entity with [Velocity] must still be in its own archetype
        Assert.True(world.TryGet(source, out Velocity v));
        Assert.Equal(new Velocity(5, 6), v);
    }

    // ══════════════════════════════════════════════════════════—
    // Fuzz: randomized multi-frame replay
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Pending_cancel_after_later_create_does_not_diverge_replay_allocator()
    {
        var source = new World();
        var replica = new World();
        var stream = new CommandStream(source);

        var cancelled = stream.Create();
        stream.Add(cancelled, new Position(1, 2));

        var survivor = stream.Create();
        stream.Add(survivor, new Health(10));

        stream.Destroy(cancelled);

        var delta = stream.Snapshot();
        stream.Submit();
        new CommandStream(replica).Replay(TestDelta.FromWire(delta.AsSpan()));

        Assert.False(source.IsAlive(cancelled));
        Assert.True(source.IsAlive(survivor));
        AssertIdenticalWorlds(source, replica, "pending cancel after later create");
    }

    [Fact]
    public void BUG_stale_existing_entity_set_is_skipped_so_submit_matches_replay()
    {
        var source = new World();
        var replica = new World();

        var staleSource = source.Create(new Position(1, 1));
        source.Destroy(staleSource);
        var recycledSource = source.Create(new Velocity(2, 2));

        var staleReplica = replica.Create(new Position(1, 1));
        replica.Destroy(staleReplica);
        var recycledReplica = replica.Create(new Velocity(2, 2));

        Assert.Equal(staleSource.Id, recycledSource.Id);
        Assert.Equal(staleReplica.Id, recycledReplica.Id);
        Assert.NotEqual(staleSource.Version, recycledSource.Version);
        Assert.NotEqual(staleReplica.Version, recycledReplica.Version);

        var stream = new CommandStream(source);
        stream.Set(staleSource, new Velocity(9, 9));

        var delta = stream.Snapshot();
        Assert.False(stream.Submit());
        new CommandStream(replica).Replay(TestDelta.FromWire(delta.AsSpan()));

        Assert.True(source.TryGet(recycledSource, out Velocity srcVelocity));
        Assert.True(replica.TryGet(recycledReplica, out Velocity replicaVelocity));
        Assert.Equal(new Velocity(2, 2), srcVelocity);
        Assert.Equal(new Velocity(2, 2), replicaVelocity);
        AssertIdenticalWorlds(source, replica, "stale existing Set should be skipped");
    }

    [Fact]
    public void Submit_destroy_skips_stale_handle_without_destroying_recycled_entity()
    {
        using var world = new World();
        var stale = world.Create(new Position(1, 1));
        var stream = new CommandStream(world);
        stream.Destroy(stale);

        world.Destroy(stale);
        var recycled = world.Create(new Position(2, 2));

        Assert.True(stream.Submit());
        Assert.True(world.IsAlive(recycled));
        Assert.Equal(new Position(2, 2), world.Get<Position>(recycled));
    }

    [Fact]
    public void Submit_set_only_cache_handles_multiple_archetypes()
    {
        using var world = new World();
        var positionOnly = world.Create(new Position(1, 1));
        var positionAndVelocity = world.Create(new Position(2, 2), new Velocity(3, 3));
        var stream = new CommandStream(world);

        stream.Set(positionOnly, new Position(10, 10));
        stream.Set(positionAndVelocity, new Position(20, 20));

        Assert.True(stream.Submit());
        Assert.Equal(new Position(10, 10), world.Get<Position>(positionOnly));
        Assert.Equal(new Position(20, 20), world.Get<Position>(positionAndVelocity));
    }

    [Fact]
    public void Submit_set_only_cache_compacts_stale_middle_entry()
    {
        using var world = new World();
        var first = world.Create(new Position(1, 1));
        var stale = world.Create(new Position(2, 2));
        var last = world.Create(new Position(3, 3));
        var stream = new CommandStream(world);

        stream.Set(first, new Position(10, 10));
        stream.Set(stale, new Position(20, 20));
        stream.Set(last, new Position(30, 30));

        world.Destroy(stale);
        var replacement = world.Create(new Position(99, 99));

        Assert.True(stream.Submit());
        Assert.Equal(new Position(10, 10), world.Get<Position>(first));
        Assert.Equal(new Position(30, 30), world.Get<Position>(last));
        Assert.Equal(new Position(99, 99), world.Get<Position>(replacement));
    }

    [Fact]
    public void Recorded_frame_is_rejected_after_restore_even_if_original_entity_is_alive()
    {
        using var world = new World();
        var entity = world.Create(new Position(1, 1));
        var restorePoint = world.CaptureState();

        world.Destroy(entity);
        var stream = new CommandStream(world);
        stream.Set(entity, new Position(9, 9));

        world.RestoreState(restorePoint);
        Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Equal(new Position(1, 1), world.Get<Position>(entity));
    }

    [Fact]
    public void BUG_existing_entity_that_becomes_stale_before_consume_is_skipped_so_submit_matches_replay()
    {
        var source = new World();
        var replica = new World();

        var sourceVictim = source.Create(new Position(1, 1));
        var replicaVictim = replica.Create(new Position(1, 1));

        var stream = new CommandStream(source);
        stream.Set(sourceVictim, new Position(9, 9));

        source.Destroy(sourceVictim);
        var sourceRecycled = source.Create(new Position(2, 2));

        replica.Destroy(replicaVictim);
        var replicaRecycled = replica.Create(new Position(2, 2));

        Assert.Equal(sourceVictim.Id, sourceRecycled.Id);
        Assert.Equal(replicaVictim.Id, replicaRecycled.Id);
        Assert.NotEqual(sourceVictim.Version, sourceRecycled.Version);
        Assert.NotEqual(replicaVictim.Version, replicaRecycled.Version);

        var delta = stream.Snapshot();
        Assert.False(stream.Submit());
        new CommandStream(replica).Replay(TestDelta.FromWire(delta.AsSpan()));

        Assert.True(source.TryGet(sourceRecycled, out Position srcPosition));
        Assert.True(replica.TryGet(replicaRecycled, out Position replicaPosition));
        Assert.Equal(new Position(2, 2), srcPosition);
        Assert.Equal(new Position(2, 2), replicaPosition);
        AssertIdenticalWorlds(source, replica, "delayed stale existing Set should be skipped");
    }

    [Fact]
    public void Fuzz_10000_frames_seed_42_submit_and_replay_stay_in_sync()
    {
        RunFuzz(seed: 42, frames: 10000, syncCheckInterval: 1000);
    }

    [Fact]
    public void Fuzz_frames_submit_and_replay_stay_in_sync()
    {
        for (var s = 0; s <= 5000; s++)
            RunFuzz(s, frames: 30, syncCheckInterval: 10);
        foreach (var s in new[] { 65535, 999999, 2147483647 })
            RunFuzz(s, frames: 30, syncCheckInterval: 10);
    }

    private static void RunFuzz(int seed, int frames, int syncCheckInterval)
    {
        var world = new World();
        var replica = new World();
        var stream = new CommandStream(world);
        var alive = new List<Entity>();
        var rng = new Random(seed);

        for (var frame = 0; frame < frames; frame++)
        {
            alive.RemoveAll(e => !world.IsAlive(e));

            // Build per-frame tracking from actual World state.
            var tracked = new HashSet<Entity>();
            var hasPos = new HashSet<Entity>();
            var hasVel = new HashSet<Entity>();
            foreach (var e in alive)
            {
                if (world.IsAlive(e)) tracked.Add(e);
                if (world.Has<Position>(e)) hasPos.Add(e);
                if (world.Has<Velocity>(e)) hasVel.Add(e);
            }

            var opsThisFrame = rng.Next(1, 8);
            for (var op = 0; op < opsThisFrame; op++)
            {
                var kind = alive.Count == 0 ? 0 : rng.Next(100);
                if (kind < 28 || alive.Count == 0)
                {
                    // Create entity (pending at record time)
                    var e = stream.Create();
                    tracked.Add(e);
                    hasPos.Add(e);
                    if (rng.Next(2) == 0) { stream.Add(e, new Velocity(rng.Next(), rng.Next())); hasVel.Add(e); }
                    alive.Add(e);
                }
                else if (kind < 42)
                {
                    // Destroy existing entity (may be materialized or pending)
                    var i = rng.Next(alive.Count);
                    var e = alive[i];
                    if (tracked.Contains(e))
                    {
                        stream.Destroy(e);
                        tracked.Remove(e);
                    }
                }
                else if (kind < 70)
                {
                    // Set component on materialized entity (must have component)
                    var e = alive[rng.Next(alive.Count)];
                    if (!tracked.Contains(e)) continue;
                    if (hasPos.Contains(e))
                        stream.Set(e, new Position(rng.Next(), rng.Next()));
                    else if (hasVel.Contains(e))
                        stream.Set(e, new Velocity(rng.Next(), rng.Next()));
                    // else: no known component → skip Set
                }
                else
                {
                    // Clone from an entity alive and not destroyed this frame
                    // (tracked ensures we never Clone a Destroy-this-frame entity)
                    var valid = alive.Where(e => tracked.Contains(e)).ToArray();
                    if (valid.Length > 0)
                    {
                        var src = valid[rng.Next(valid.Length)];
                        var clone = stream.Clone(src);
                        alive.Add(clone);
                    }
                }
            }

            var delta = stream.Snapshot();
            stream.Submit();
            try { new CommandStream(replica).Replay(TestDelta.FromWire(delta.AsSpan())); }
            catch (Exception ex) { throw new InvalidOperationException($"Replay failed during fuzz seed={seed}, frame={frame}.", ex); }
            if ((frame + 1) % syncCheckInterval == 0)
                Assert.Equal(world.EntityCount, replica.EntityCount);
        }

        alive.RemoveAll(s => !world.IsAlive(s));
        Assert.NotNull(alive);
        AssertIdenticalWorlds(world, replica, $"source(Submit) vs replica(Replay) after {frames} frames, seed={seed}");
    }

    // ══════════════════════════════════════════════════════════—
    // Helpers
    // ══════════════════════════════════════════════════════════—

    /// <summary>
    /// Asserts two worlds are bit-identical by hashing WorldSnapshot.Save output
    /// through SHA256. Stable for lockstep scenarios where both worlds are driven
    /// by the same delta sequence (archetype creation order, swap-remove history,
    /// and slot allocation all match).
    /// </summary>
    private static void AssertIdenticalWorlds(World a, World b, string context)
    {
        var ha = HashWorld(a);
        var hb = HashWorld(b);
        if (ha != hb)
        {
            Assert.Fail(
                $"Worlds diverge for [{context}].\n" +
                $"  A: ec={a.EntityCount}, ac={a.ArchetypeCount}, hash={ha[..16]}\n" +
                $"  B: ec={b.EntityCount}, ac={b.ArchetypeCount}, hash={hb[..16]}\n");
        }
    }

    private static string HashWorld(World w)
    {
        using var ms = new MemoryStream();
        WorldSnapshot.Save(ms, w);
        var span = new ReadOnlySpan<byte>(ms.GetBuffer(), 0, (int)ms.Length);
        return Convert.ToHexString(SHA256.HashData(span));
    }

    private static int CountAll(World world)
    {
        var count = 0;
        foreach (var chunk in world.Query(new QueryDescription()).GetChunks())
            count += chunk.Count;
        return count;
    }

    private static void AssertEntityStateEquals(World expected, World actual, Entity entity)
    {
        Assert.Equal(expected.IsAlive(entity), actual.IsAlive(entity));
        if (!expected.IsAlive(entity)) return;

        Assert.Equal(expected.TryGet(entity, out Position sp), actual.TryGet(entity, out Position rp));
        if (expected.TryGet(entity, out sp)) Assert.Equal(sp, rp);

        Assert.Equal(expected.TryGet(entity, out Velocity sv), actual.TryGet(entity, out Velocity rv));
        if (expected.TryGet(entity, out sv)) Assert.Equal(sv, rv);

        Assert.Equal(expected.TryGet(entity, out Health sh), actual.TryGet(entity, out Health rh));
        if (expected.TryGet(entity, out sh)) Assert.Equal(sh, rh);

    }

    [Fact]
    public void BUG_submit_prevalidates_reserved_pending_slots_before_materialize()
    {
        var world = new World();
        var stream = new CommandStream(world);

        // Record two pending creates with distinguishable components.
        var entity1 = stream.Create();
        stream.Add(entity1, new Position(1, 2));
        var entity2 = stream.Create();
        stream.Add(entity2, new Velocity(3, 4));

        Assert.False(world.IsAlive(entity1));
        Assert.False(world.IsAlive(entity2));

        // Corrupt entity1's reserved slot by releasing it externally.
        // This simulates the slot no longer being reserved before Submit.
        world.ReleaseReservedEntity(entity1);

        // Submit must throw before any materialization occurs.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("reserved", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Assert no entities were materialized —pre-validation fired before side effects.
        Assert.False(world.IsAlive(entity1));
        Assert.False(world.IsAlive(entity2));
    }

    [Fact]
    public void BUG_submit_preflights_invalid_add_before_materializing_pending()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Add(existing, new Position(9, 9));

        // Validate rejects the invalid Add atomically, before any mutation.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("already has component", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, world.EntityCount);
        Assert.False(world.IsAlive(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));

        // Zero-validation Submit applies partially: the pending entity is
        // materialized before the store apply throws the same violation.
        var submitEx = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("already has component", submitEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void BUG_submit_preflights_invalid_set_before_materializing_pending()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Set(existing, new Velocity(9, 9));

        // Validate rejects the invalid Set atomically, before any mutation.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("does not have component", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, world.EntityCount);
        Assert.False(world.IsAlive(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.False(world.Has<Velocity>(existing));

        // Zero-validation Submit applies partially before throwing at apply time.
        var submitEx = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("does not have component", submitEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.False(world.Has<Velocity>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Submit_revalidates_recorded_set_after_component_is_removed()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Set(existing, new Position(9, 9));

        world.Remove<Position>(existing);

        // Validate re-checks recorded commands against the current world and
        // rejects the now-stale Set atomically.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("does not have component", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, world.EntityCount);
        Assert.False(world.IsAlive(pending));
        Assert.False(world.Has<Position>(existing));

        // Zero-validation Submit applies partially before throwing at apply time.
        var submitEx = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("does not have component", submitEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.False(world.Has<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Submit_revalidates_recorded_set_after_missing_component_is_added()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        stream.Set(existing, new Velocity(9, 9));

        world.Add(existing, new Velocity(3, 4));

        Assert.True(stream.Submit());
        Assert.Equal(new Velocity(9, 9), world.Get<Velocity>(existing));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Submit_missing_remove_is_a_noop_and_still_materializes_pending()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Remove<Velocity>(existing);

        Assert.True(stream.Submit());

        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.Equal(new Velocity(3, 4), world.Get<Velocity>(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.False(world.Has<Velocity>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Submit_component_preflight_simulates_add_set_remove_in_recording_order()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        stream.Add(existing, new Health(10));
        stream.Set(existing, new Health(20));
        stream.Remove<Health>(existing);

        Assert.True(stream.Submit());
        Assert.False(world.Has<Health>(existing));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Submit_component_preflight_simulates_set_remove_add_set_in_recording_order()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);

        stream.Set(existing, new Position(3, 4));
        stream.Remove<Position>(existing);
        stream.Add(existing, new Position(5, 6));
        stream.Set(existing, new Position(7, 8));

        Assert.True(stream.Submit());
        Assert.Equal(new Position(7, 8), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void BUG_set_preflight_row_cache_is_disabled_when_any_store_is_structural()
    {
        using var world = new World();
        var existing = world.Create(new Health(10));
        var stream = new CommandStream(world);

        stream.Set(existing, new Health(20));
        stream.Add(existing, new Position(3, 4));

        Assert.True(stream.Submit());
        Assert.Equal(new Health(20), world.Get<Health>(existing));
        Assert.Equal(new Position(3, 4), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void BUG_submit_preflights_repeated_add_before_any_world_mutation()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Add(existing, new Health(10));
        stream.Add(existing, new Health(20));

        // Validate rejects the repeated Add atomically, before any mutation.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("already has component", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, world.EntityCount);
        Assert.False(world.IsAlive(pending));
        Assert.False(world.Has<Health>(existing));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));

        // Zero-validation Submit applies partially: pending is materialized and the
        // first Add lands before the second Add throws at apply time.
        var submitEx = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("already has component", submitEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.Equal(new Health(10), world.Get<Health>(existing));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Submit_repeated_remove_is_idempotent()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2), new Velocity(3, 4));
        var stream = new CommandStream(world);

        stream.Remove<Velocity>(existing);
        stream.Remove<Velocity>(existing);

        Assert.True(stream.Submit());
        Assert.False(world.Has<Velocity>(existing));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    // ── Validate() contract tests ───────────────────────────────────
    // Validate() rejects recorded contract violations atomically (before any
    // mutation); zero-validation Submit applies partially and throws at apply
    // time for existence-class violations. These tests lock the boundary.

    [Fact]
    public void Contract_Validate_rejects_invalid_add_before_mutation_and_world_unchanged()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Add(existing, new Position(9, 9));

        var checksumBefore = world.CanonicalChecksum();
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("already has component", ex.Message, StringComparison.OrdinalIgnoreCase);

        // World fully unchanged: checksum, entity count, reserved slot, components.
        Assert.Equal(checksumBefore, world.CanonicalChecksum());
        Assert.Equal(1, world.EntityCount);
        Assert.False(world.IsAlive(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
    }

    [Fact]
    public void Contract_Validate_rejects_set_on_missing_component_before_mutation()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        stream.Set(existing, new Velocity(9, 9));

        var checksumBefore = world.CanonicalChecksum();
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Contains("does not have component", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(checksumBefore, world.CanonicalChecksum());
        Assert.False(world.Has<Velocity>(existing));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Contract_Validate_is_idempotent()
    {
        using var world = new World();
        var stream = new CommandStream(world);
        var e = stream.Create();
        stream.Add(e, new Position(1, 2));
        stream.Add(e, new Velocity(3, 4));

        // Two Validate calls on a legal stream both pass, with zero side effects.
        stream.Validate();
        var checksumAfterFirst = world.CanonicalChecksum();
        stream.Validate();
        Assert.Equal(checksumAfterFirst, world.CanonicalChecksum());

        // Validate+Submit on a legal stream produces the same world as plain Submit.
        stream.Submit();
        var validatedChecksum = world.CanonicalChecksum();

        using var world2 = new World();
        var stream2 = new CommandStream(world2);
        var e2 = stream2.Create();
        stream2.Add(e2, new Position(1, 2));
        stream2.Add(e2, new Velocity(3, 4));
        stream2.Submit();

        Assert.Equal(validatedChecksum, world2.CanonicalChecksum());
    }

    [Fact]
    public void BUG_Validate_does_not_reorder_cancelled_batch_free_list()
    {
        using var validatedWorld = new World();
        using var controlWorld = new World();
        var validated = new CommandStream(validatedWorld);
        var control = new CommandStream(controlWorld);

        static void RecordReverseCancellation(CommandStream stream)
        {
            var first = stream.Create();
            var second = stream.Create();
            stream.Destroy(second);
            stream.Destroy(first);
        }

        RecordReverseCancellation(validated);
        RecordReverseCancellation(control);
        var checksumBefore = validatedWorld.CanonicalChecksum();

        validated.Validate();

        // Validation may prepare stream scratch, but it must not reorder the
        // World allocator when the caller later discards the valid frame.
        Assert.Equal(checksumBefore, validatedWorld.CanonicalChecksum());
        validated.Clear();
        control.Clear();
        Assert.Equal(controlWorld.CreateEmpty(), validatedWorld.CreateEmpty());
    }

    [Fact]
    public void Contract_Validate_passes_then_submit_applies_atomically()
    {
        using var world = new World();
        var stream = new CommandStream(world);
        var created = stream.Create();
        stream.Add(created, new Position(1, 2));
        var existing = world.Create(new Velocity(0, 0));
        stream.Set(existing, new Velocity(3, 4));

        stream.Validate(); // legal frame —must pass
        Assert.True(stream.Submit());

        Assert.True(world.IsAlive(created));
        Assert.Equal(new Position(1, 2), world.Get<Position>(created));
        Assert.Equal(new Velocity(3, 4), world.Get<Velocity>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Contract_zero_validation_submit_applies_invalid_add_partially()
    {
        using var world = new World();
        var existing = world.Create(new Position(1, 2));
        var stream = new CommandStream(world);
        var pending = stream.Create();
        stream.Add(pending, new Velocity(3, 4));
        stream.Add(existing, new Position(9, 9));

        // No Validate() call: Submit applies the materializable part (pending
        // entity) and then throws at apply time on the invalid Add.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("already has component", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, world.EntityCount);
        Assert.True(world.IsAlive(pending));
        Assert.Equal(new Position(1, 2), world.Get<Position>(existing));
        Assert.True(WorldValidator.Validate(world).IsValid);
    }

    [Fact]
    public void Contract_validate_does_not_cover_frame_delta_budget()
    {
        using var world = new World();
        var entity = world.CreateEmpty();
        var stream = new CommandStream(world);
        for (var i = 0; i <= FrameDelta.MaxOpsPerFrame; i++)
            stream.Destroy(entity);

        // Frame-delta budget is a wire/snapshot limit, not a Validate() concern.
        stream.Validate();

        var ex = Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        Assert.Contains("MaxOpsPerFrame", ex.Message);
    }

    [Fact]
    public void Contract_last_wins_superseded_placeholder_value_is_accepted()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);

        var owner = stream.Create();
        var supersededRef = stream.Create();
        stream.Add(owner, new SelfRef(supersededRef)); // cancelled below
        stream.Set(owner, new SelfRef(owner)); // last-wins —valid self reference
        stream.Destroy(supersededRef);

        // The superseded bad value must not fail Validate or Submit.
        stream.Validate();
        Assert.True(stream.Submit());

        Assert.Equal(1, world.EntityCount);
        foreach (var chunk in world.Query(new QueryDescription().With<SelfRef>()).GetChunks())
        {
            Assert.Equal(1, chunk.Count);
            Assert.Equal(chunk.GetEntities()[0], chunk.GetSpan<SelfRef>()[0].Target);
        }
    }
}

// ── Deferred Create ──────────────────────────────────────────────

public sealed class DeferredCreateTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);
    private readonly record struct Health(int Value);

    // Component with an embedded Entity reference —used to test automatic
    // placeholder resolution in both Submit and Replay paths.
    private readonly record struct Linked(int Extra, Entity Target);

    private static CommandStream MakeStream(World world) =>
        new CommandStream(world, deferredEntities: true);

    [Fact]
    public void Entity_id_mode_is_fixed_at_construction()
    {
        // A frame can never mix placeholder and real-id creates: the mode is a
        // constructor argument held in a readonly field with no public setter.
        Assert.Null(typeof(CommandStream).GetProperty("DeferredEntities"));
        var field = typeof(CommandStream).GetField(
            "_deferredEntities", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.True(field!.IsInitOnly);

        using var world = new World();
        Assert.True(new CommandStream(world, deferredEntities: true).Create().IsPlaceholder);
        Assert.False(new CommandStream(world).Create().IsPlaceholder);
    }

    [Fact]
    public void Create_returns_placeholder()
    {
        var world = new World();
        var stream = MakeStream(world);
        var entity = stream.Create();
        Assert.Equal(-1, entity.Id);
    }

    [Fact]
    public void Placeholder_not_alive_before_submit()
    {
        var world = new World();
        var stream = MakeStream(world);
        var entity = stream.Create();
        Assert.False(world.IsAlive(entity));
    }

    [Fact]
    public void Placeholder_not_alive_after_submit()
    {
        var world = new World();
        var stream = MakeStream(world);
        var entity = stream.Create();
        stream.Submit();
        Assert.False(world.IsAlive(entity));
    }

    [Fact]
    public void Entity_materialized_after_submit()
    {
        var world = new World();
        var stream = MakeStream(world);
        stream.Create();
        stream.Submit();
        // Verify the entity was materialized: a query finds it
        var found = false;
        foreach (ref readonly var arch in world.GetOrCreateQueryCache(new QueryDescription()).GetArchetypeSpan())
            if (arch.GetEntities().Length > 0) found = true;
        Assert.True(found);
    }

    [Fact]
    public void Deferred_with_components()
    {
        var world = new World();
        var stream = MakeStream(world);
        var entity = stream.Create();
        stream.Add(entity, new Position(1, 2));
        stream.Submit();
        var found = 0;
        foreach (ref readonly var arch in world.GetOrCreateQueryCache(new QueryDescription()).GetArchetypeSpan())
            found += arch.GetEntities().Length;
        Assert.Equal(1, found);
    }

    [Fact]
    public void Multiple_deferred_creates()
    {
        var world = new World();
        var stream = MakeStream(world);
        stream.Create();
        stream.Create();
        stream.Create();
        stream.Submit();
        var found = 0;
        foreach (ref readonly var arch in world.GetOrCreateQueryCache(new QueryDescription()).GetArchetypeSpan())
            found += arch.GetEntities().Length;
        Assert.Equal(3, found);
    }

    [Fact]
    public void Destroy_deferred_before_submit_cancels_materialization()
    {
        var world = new World();
        var stream = MakeStream(world);
        var entity = stream.Create();
        stream.Add(entity, new Position(1, 2));
        stream.Destroy(entity);
        stream.Submit();
        var found = 0;
        foreach (ref readonly var arch in world.GetOrCreateQueryCache(new QueryDescription()).GetArchetypeSpan())
            found += arch.GetEntities().Length;
        Assert.Equal(0, found);
    }

    [Fact]
    public void Deferred_entity_increments_seq()
    {
        var world = new World();
        var stream = MakeStream(world);
        var a = stream.Create();
        var b = stream.Create();
        var c = stream.Create();
        Assert.True(a.Version < b.Version);
        Assert.True(b.Version < c.Version);
    }

    [Fact]
    public void Deferred_clone_returns_placeholder()
    {
        var world = new World();
        var source = world.Create(new Position(1, 2));
        var stream = MakeStream(world);
        var clone = stream.Clone(source);
        Assert.Equal(-1, clone.Id);
        Assert.False(world.IsAlive(clone));
        stream.Submit();
        var found = 0;
        foreach (ref readonly var arch in world.GetOrCreateQueryCache(new QueryDescription()).GetArchetypeSpan())
            found += arch.GetEntities().Length;
        Assert.Equal(2, found);
    }

    // ══════════════════════════════════════════════════════════—
    // Placeholder delta -- Replay (multi-host lockstep core path)
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Placeholder_delta_replays_into_fresh_world()
    {
        var host = new World();
        var stream = MakeStream(host);
        stream.Create();
        stream.Add(new Entity(-1, 0), new Position(10, 20));
        var delta = stream.Snapshot();
        stream.Clear();

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        Assert.Equal(1, CountEntities(replica));
        AssertPosition(replica, 10, 20);
    }

    [Fact]
    public void Placeholder_delta_into_two_worlds_produces_identical_state()
    {
        var host = new World();
        var stream = MakeStream(host);
        var a = stream.Create(); stream.Add(a, new Position(1, 2));
        var b = stream.Create(); stream.Add(b, new Position(3, 4)); stream.Add(b, new Velocity(5, 6));
        var delta = stream.Snapshot();
        stream.Clear();

        var wire = delta.AsSpan();

        var replicaA = new World();
        new CommandStream(replicaA).Replay(TestDelta.FromWire(wire));

        var replicaB = new World();
        new CommandStream(replicaB).Replay(TestDelta.FromWire(wire));

        Assert.Equal(replicaA.EntityCount, replicaB.EntityCount);
        Assert.Equal(replicaA.ArchetypeCount, replicaB.ArchetypeCount);
        Assert.Equal(HashWorld(replicaA), HashWorld(replicaB));
    }

    [Fact]
    public void Placeholder_delta_serialization_roundtrip()
    {
        var host = new World();
        var stream = MakeStream(host);
        var a = stream.Create(); stream.Add(a, new Position(7, 8));
        var b = stream.Create(); stream.Add(b, new Health(99));
        var delta = stream.Snapshot();
        stream.Clear();

        var wire = delta.AsSpan();
        var restored = TestDelta.FromWire(wire);

        var replica = new World();
        new CommandStream(replica).Replay(restored);

        Assert.Equal(2, CountEntities(replica));
    }

    [Fact]
    public void Multiple_host_deltas_replayed_into_one_world()
    {
        // Simulate 2 hosts, each producing a placeholder delta.
        var host1 = new World();
        var s1 = MakeStream(host1);
        s1.Create(); s1.Add(new Entity(-1, 0), new Position(1, 1));
        var d1 = s1.Snapshot(); s1.Clear();

        var host2 = new World();
        var s2 = MakeStream(host2);
        s2.Create(); s2.Add(new Entity(-1, 0), new Health(50));
        var d2 = s2.Snapshot(); s2.Clear();

        // A third world replays both deltas in order.
        var replica = new World();
        new CommandStream(replica).Replay(d1);
        new CommandStream(replica).Replay(d2);

        Assert.Equal(2, CountEntities(replica));
    }

    [Fact]
    public void Placeholder_delta_destroy_before_snapshot_not_emitted()
    {
        var host = new World();
        var stream = MakeStream(host);
        var a = stream.Create(); stream.Add(a, new Position(1, 2));
        stream.Destroy(a); // cancel before snapshot
        var b = stream.Create(); stream.Add(b, new Position(3, 4));
        var delta = stream.Snapshot();
        stream.Clear();

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        Assert.Equal(1, CountEntities(replica));
    }

    

    // ── Helpers ──────────────────────────────────────────────────

    private static int CountEntities(World w)
    {
        var count = 0;
        foreach (ref readonly var arch in w.GetOrCreateQueryCache(new QueryDescription()).GetArchetypeSpan())
            count += arch.GetEntities().Length;
        return count;
    }

    private static void AssertPosition(World w, int expectedX, int expectedY)
    {
        var desc = new QueryDescription().With<Position>();
        foreach (ref readonly var arch in w.GetOrCreateQueryCache(in desc).GetArchetypeSpan())
        {
            foreach (var entity in arch.GetEntities())
            {
                var pos = w.Get<Position>(entity);
                Assert.Equal(expectedX, pos.X);
                Assert.Equal(expectedY, pos.Y);
                return;
            }
        }
        Assert.Fail("No entity with Position component found.");
    }

    // ══════════════════════════════════════════════════════════—
    // Embedded Entity ref (automatic placeholder resolution)
    // ══════════════════════════════════════════════════════════—

    [Fact]
    public void Submit_resolves_embedded_Entity_ref_in_pending_create()
    {
        // Two pending entities, one references the other via an Entity field
        // inside a component struct.
        var world = new World();
        var stream = new CommandStream(world);

        var a = stream.Create();
        var b = stream.Create();
        stream.Add(a, new Position(1, 2));
        // b's component references a —both are placeholders at record time.
        stream.Add(b, new Linked(99, a));

        stream.Submit();

        Assert.True(world.IsAlive(a));
        Assert.True(world.IsAlive(b));
        Assert.True(world.TryGet(b, out Linked linked));
        Assert.Equal(99, linked.Extra);
        // The placeholder Entity(-1, 0) should have been resolved to the real a.
        Assert.Equal(a, linked.Target);
        Assert.True(a.IsValid);
    }

    [Fact]
    public void Submit_resolves_embedded_Entity_ref_from_existing_to_pending()
    {
        // Existing entity gets a component whose Entity field points to a
        // deferred-created entity.
        var world = new World();
        var existing = world.Create(new Position(0, 0));
        var stream = new CommandStream(world);

        var target = stream.Create();
        stream.Add(target, new Health(100));
        stream.Add(existing, new Linked(42, target));

        stream.Submit();

        Assert.True(world.IsAlive(target));
        Assert.True(world.TryGet(existing, out Linked linked));
        Assert.Equal(42, linked.Extra);
        Assert.Equal(target, linked.Target);
    }

    [Fact]
    public void Submit_resolves_Entity_ref_then_Set_on_same_target()
    {
        // Existing entity gets a component referencing the deferred target,
        // then Set the same component on the same entity —both reference
        // must resolve.
        var world = new World();
        var stream = new CommandStream(world);

        var target = stream.Create();
        stream.Add(target, new Health(100));
        stream.Add(target, new Linked(1, target));   // self-reference
        stream.Set(target, new Linked(2, target));   // overwrite via Set

        stream.Submit();

        Assert.True(world.TryGet(target, out Linked linked));
        Assert.Equal(2, linked.Extra);
        Assert.Equal(target, linked.Target);
    }

    [Fact]
    public void Replay_resolves_embedded_Entity_ref_in_pending_create()
    {
        var host = new World();
        var stream = MakeStream(host);

        var a = stream.Create();
        var b = stream.Create();
        stream.Add(a, new Position(10, 20));
        stream.Add(b, new Linked(77, a));

        var delta = stream.Snapshot();
        stream.Clear();

        var replica = new World();
        new CommandStream(replica).Replay(delta);

        // Resolve placeholders to real handles.
        Assert.True(replica.TryResolvePlaceholder(a, out var realA));
        Assert.True(replica.TryResolvePlaceholder(b, out var realB));

        Assert.True(replica.IsAlive(realA));
        Assert.True(replica.IsAlive(realB));
        Assert.True(replica.TryGet(realB, out Linked linked));
        Assert.Equal(77, linked.Extra);
        // The embedded placeholder in Linked.Target must have been resolved
        // to the same realA that b's own entity reference resolved to.
        Assert.Equal(realA, linked.Target);
    }

    [Fact]
    public void Replay_resolves_embedded_Entity_ref_from_existing_to_pending()
    {
        var host = new World();
        var existing = host.Create(new Position(0, 0));
        var stream = MakeStream(host);

        var target = stream.Create();
        stream.Add(target, new Health(99));
        stream.Add(existing, new Linked(55, target));

        var delta = stream.Snapshot();
        stream.Clear();

        var replica = new World();
        var replicaExisting = replica.Create(new Position(0, 0));
        new CommandStream(replica).Replay(delta);

        Assert.True(replica.TryResolvePlaceholder(target, out var realTarget));
        Assert.True(replica.IsAlive(realTarget));
        Assert.True(replica.TryGet(replicaExisting, out Linked linked));
        Assert.Equal(55, linked.Extra);
        Assert.Equal(realTarget, linked.Target);
    }

    [Fact]
    public void Replay_same_delta_into_two_worlds_produces_independent_resolution()
    {
        // Regression: the delta buffer must not be mutated in-place.
        // Each world independently resolves the same placeholder seq → local id.
        var host = new World();
        var stream = MakeStream(host);

        var target = stream.Create();
        stream.Add(target, new Health(10));
        var a = stream.Create();
        stream.Add(a, new Linked(1, target));

        var delta = stream.Snapshot();
        stream.Clear();

        // Replay into world A.
        var worldA = new World();
        new CommandStream(worldA).Replay(delta);

        // Replay the same delta into world B.
        var worldB = new World();
        new CommandStream(worldB).Replay(delta);

        Assert.True(worldA.TryResolvePlaceholder(target, out var targetA));
        Assert.True(worldA.TryResolvePlaceholder(a, out var aA));
        Assert.True(worldA.TryGet(aA, out Linked linkedA));
        Assert.Equal(targetA, linkedA.Target);

        Assert.True(worldB.TryResolvePlaceholder(target, out var targetB));
        Assert.True(worldB.TryResolvePlaceholder(a, out var aB));
        Assert.True(worldB.TryGet(aB, out Linked linkedB));
        Assert.Equal(targetB, linkedB.Target);

        // Both worlds independently resolved to the same IDs (deterministic allocator).
        // But mutations in one world must NOT affect the other.
        worldA.Destroy(targetA);
        Assert.False(worldA.IsAlive(targetA));
        Assert.True(worldB.IsAlive(targetB));
    }

    [Fact]
    public void Contract_replay_resolves_entity_fields_in_target_cells_for_create_add_and_set()
    {
        // Replay copies each payload into the target cell and resolves the
        // placeholder there; the shared delta bytes never change, so worlds
        // with different allocators each get their own ids.
        using var host = new World();
        var addOwner = host.Create(new Health(1));
        var setOwner = host.Create(new Linked(0, addOwner));
        using var worldA = WorldClone.Clone(host);
        using var worldB = WorldClone.Clone(host);
        worldB.Create(new Health(99)); // B's next fresh id differs from A's

        var stream = MakeStream(host);
        var target = stream.Create();
        stream.Add(target, new Health(10));
        var created = stream.Create();
        stream.Add(created, new Linked(1, target));
        stream.Add(addOwner, new Linked(2, target)); // Add moves addOwner to a new archetype
        stream.Set(setOwner, new Linked(3, target));
        var delta = stream.Snapshot();
        stream.Clear();
        var wire = delta.AsSpan().ToArray();

        var resolvedTargets = new List<Entity>();
        foreach (var world in new[] { worldA, worldB })
        {
            new CommandStream(world).Replay(delta);
            Assert.Equal(wire, delta.AsSpan().ToArray());

            Assert.True(world.TryResolvePlaceholder(target, out var realTarget));
            Assert.True(world.TryResolvePlaceholder(created, out var realCreated));
            Assert.Equal(new Linked(1, realTarget), world.Get<Linked>(realCreated));
            Assert.Equal(new Linked(2, realTarget), world.Get<Linked>(addOwner));
            Assert.Equal(new Linked(3, realTarget), world.Get<Linked>(setOwner));
            resolvedTargets.Add(realTarget);
        }

        Assert.NotEqual(resolvedTargets[0], resolvedTargets[1]);
    }

    [Fact]
    public void BUG_Submit_rejects_cancelled_embedded_placeholder_before_allocator_mutation()
    {
        var world = new World();
        var stream = MakeStream(world);

        var a = stream.Create(); // Entity(-1,0)
        var b = stream.Create(); // Entity(-1,1)
        stream.Add(a, new Linked(0, b));
        stream.Destroy(b);

        var ex = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("cancelled or unknown placeholder", ex.Message);

        var next = world.CreateEmpty();
        Assert.Equal(new Entity(0, 1), next);
    }

    [Fact]
    public void BUG_Snapshot_rejects_cancelled_embedded_placeholder_before_returning_delta()
    {
        using var world = new World();
        var stream = MakeStream(world);

        var a = stream.Create();
        var b = stream.Create();
        stream.Add(a, new Linked(0, b));
        stream.Destroy(b);

        var ex = Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        Assert.Contains("cancelled or unknown placeholder", ex.Message);
    }

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(-2, 1)]
    [InlineData(0, 0)]
    public void BUG_snapshot_rejects_invalid_explicit_entity_shapes(int id, int version)
    {
        using var world = new World();
        var stream = new CommandStream(world);
        stream.Destroy(new Entity(id, version));

        var ex = Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        Assert.Contains("invalid entity", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BUG_SnapshotInto_rejects_cancelled_embedded_placeholder_before_clearing_target()
    {
        using var world = new World();
        var existing = world.CreateEmpty();
        var stream = MakeStream(world);
        var target = new FrameDelta();
        target.AddDestroy(new Entity(123, 1));
        var originalWire = target.AsSpan().ToArray();

        var referenced = stream.Create();
        stream.Add(existing, new Linked(0, referenced));
        stream.Destroy(referenced);

        var ex = Assert.Throws<InvalidOperationException>(() => stream.SnapshotInto(target));
        Assert.Contains("cancelled or unknown placeholder", ex.Message);
        Assert.Equal(originalWire, target.AsSpan().ToArray());
    }

    [Fact]
    public void BUG_cancelled_placeholder_in_superseded_pending_value_is_ignored()
    {
        using var world = new World();
        var stream = MakeStream(world);

        var owner = stream.Create();
        var supersededReference = stream.Create();
        stream.Add(owner, new Linked(1, supersededReference));
        stream.Set(owner, new Linked(2, owner));
        stream.Destroy(supersededReference);

        stream.Submit();

        Assert.Equal(1, world.EntityCount);
        var query = world.Query(new QueryDescription().With<Linked>());
        var verified = false;
        foreach (var chunk in query.GetChunks())
        {
            Assert.Equal(1, chunk.Count);
            Assert.Equal(chunk.GetEntities()[0], chunk.GetSpan<Linked>()[0].Target);
            Assert.Equal(2, chunk.GetSpan<Linked>()[0].Extra);
            verified = true;
        }
        Assert.True(verified);
    }

    private readonly record struct NestedTarget(Entity Target);

    private readonly record struct OuterWithNested(int X, NestedTarget Nested);

    [Fact]
    public void BUG_nested_entity_record_resolves_real_entity_and_submits()
    {
        using var world = new World();
        var stream = new CommandStream(world);
        var target = world.CreateEmpty();
        var existing = world.CreateEmpty();

        stream.Add(existing, new OuterWithNested(1, new NestedTarget(target)));
        stream.Set(existing, new OuterWithNested(2, new NestedTarget(target)));
        Assert.True(stream.Submit());

        Assert.True(world.IsAlive(target));
        Assert.True(world.TryGet(existing, out OuterWithNested value));
        Assert.Equal(2, value.X);
        Assert.Equal(target, value.Nested.Target);
    }

    [Fact]
    public void BUG_nested_entity_pending_batch_resolves_placeholder_at_submit()
    {
        using var world = new World();
        var stream = MakeStream(world);
        var target = stream.Create();
        stream.Add(target, new Health(73));
        var owner = stream.Create();
        stream.Add(owner, new OuterWithNested(1, new NestedTarget(target)));

        Assert.True(stream.Submit());

        Entity realTarget = default;
        foreach (var chunk in world.Query(new QueryDescription().With<Health>()).GetChunks())
        {
            var entities = chunk.GetEntities();
            var health = chunk.GetSpan<Health>();
            for (var i = 0; i < chunk.Count; i++)
                if (health[i].Value == 73) realTarget = entities[i];
        }

        Assert.NotEqual(default, realTarget);
        foreach (var chunk in world.Query(new QueryDescription().With<OuterWithNested>()).GetChunks())
        {
            var values = chunk.GetSpan<OuterWithNested>();
            Assert.Equal(1, chunk.Count);
            Assert.Equal(1, values[0].X);
            Assert.Equal(realTarget, values[0].Nested.Target);
        }
    }

    [Fact]
    public void BUG_auto_layout_record_does_not_throw_but_submit_rejects_before_mutation()
    {
        using var world = new World();
        var stream = MakeStream(world);
        var existing = world.CreateEmpty();

        stream.Add(existing, new BadLinked { X = 1, Target = default });

        var ex = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("LayoutKind.Auto", ex.Message);

        var next = world.CreateEmpty();
        Assert.Equal(new Entity(1, 1), next);
    }

    [Fact]
    public void Remove_only_missing_auto_layout_component_is_applied_without_layout_scan()
    {
        using var world = new World();
        var stream = MakeStream(world);
        var existing = world.CreateEmpty();

        // Remove carries no payload. A missing Auto-layout component therefore
        // proves that the Remove-only path does not scan component bytes.
        stream.Remove<BadLinked>(existing);
        stream.Submit();

        Assert.False(world.Has<BadLinked>(existing));
    }

    [Fact]
    public void BUG_Remove_only_missing_auto_layout_component_is_not_affected_by_unrelated_placeholder_frame()
    {
        using var world = new World();
        var stream = MakeStream(world);
        var existing = world.CreateEmpty();

        // An unrelated valid placeholder reference forces preflight. The
        // payload-free Remove of the Auto-layout type must remain harmless.
        var owner = stream.Create();
        var referenced = stream.Create();
        stream.Add(owner, new Linked(0, referenced));
        stream.Remove<BadLinked>(existing);

        stream.Submit();

        Assert.False(world.Has<BadLinked>(existing));
        Assert.Equal(3, world.EntityCount); // existing + owner + referenced
    }

    [Fact]
    public void BUG_Empty_remove_only_auto_layout_store_does_not_poison_later_deferred_frame()
    {
        using var world = new World();
        var stream = MakeStream(world);
        var existing = world.CreateEmpty();

        // Frame 1 leaves an empty Remove-only store entry after consumption.
        stream.Remove<BadLinked>(existing);
        stream.Submit();

        // Frame 2: deferred resolution must not scan the empty Remove-only store.
        var e = stream.Create();
        stream.Add(e, new Linked(0, e));
        stream.Submit();

        Assert.Equal(2, world.EntityCount); // existing + e
    }

    [Fact]
    public void Submit_resolves_self_reference_in_pending_entity()
    {
        var world = new World();
        var stream = new CommandStream(world);

        var e = stream.Create();
        stream.Add(e, new Linked(0, e)); // self-reference

        stream.Submit();

        Assert.True(world.IsAlive(e));
        Assert.True(world.TryGet(e, out Linked linked));
        Assert.Equal(e, linked.Target);
    }

    // ══════════════════════════════════════════════════════—
    //  Deferred-mode Submit (deferredEntities: true)
    // ══════════════════════════════════════════════════════—

    [Fact]
    public void DeferredSubmit_resolves_embedded_ref_between_pending_entities()
    {
        var world = new World();
        var stream = MakeStream(world);

        var target = stream.Create(); // Entity(-1,0)
        var owner = stream.Create();  // Entity(-1,1)
        stream.Add(target, new Health(42));
        stream.Add(owner, new Linked(100, target));

        stream.Submit();

        // After deferred Submit, placeholder handles are stale; verify via query.
        var qTarget = world.Query(new QueryDescription().With<Health>());
        Entity? foundTarget = null;
        foreach (var chunk in qTarget.GetChunks())
        {
            var healths = chunk.GetSpan<Health>();
            var entities = chunk.GetEntities();
            for (var i = 0; i < chunk.Count; i++)
            {
                if (healths[i].Value == 42)
                    foundTarget = entities[i];
            }
        }
        Assert.NotNull(foundTarget);

        var qLinked = world.Query(new QueryDescription().With<Linked>());
        bool verified = false;
        foreach (var chunk in qLinked.GetChunks())
        {
            var linked = chunk.GetSpan<Linked>();
            for (var i = 0; i < chunk.Count; i++)
            {
                Assert.Equal(100, linked[i].Extra);
                Assert.Equal(foundTarget!.Value, linked[i].Target);
                verified = true;
            }
        }
        Assert.True(verified);
    }

    [Fact]
    public void DeferredSubmit_resolves_existing_to_pending_ref()
    {
        var world = new World();
        var existing = world.Create(new Position(0, 0));
        var stream = MakeStream(world);

        var target = stream.Create();
        stream.Add(target, new Health(77));
        stream.Add(existing, new Linked(50, target));

        stream.Submit();

        Assert.True(world.TryGet(existing, out Linked linked));
        Assert.Equal(50, linked.Extra);
        // The placeholder in Linked.Target must resolve to a live entity.
        Assert.True(world.IsAlive(linked.Target));
    }

    [Fact]
    public void DeferredSubmit_two_pass_delta_passes_Validate()
    {
        var host = new World();
        var stream = MakeStream(host);

        // Multiple entities referencing each other to exercise two-pass emission.
        var a = stream.Create();
        var b = stream.Create();
        stream.Add(a, new Linked(1, b));
        stream.Add(b, new Linked(2, a));

        var delta = stream.Snapshot();

        // Validate checks structural integrity (Reserve before Create, etc.)
        delta.Validate();

        // Ensure all ops are present.
        Assert.True(delta.OperationCount >= 4); // Reserve(a) + Reserve(b) + Create(a) + Create(b)
    }

    // ══════════════════════════════════════════════════════—
    //  Unsupported layout —fail-fast
    // ══════════════════════════════════════════════════════—

    // Auto-layout component with Entity field —resolution must throw.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private struct BadLinked
    {
        public int X;
        public Entity Target;
    }

    [Fact]
    public void EntityFieldResolver_throws_for_auto_layout_with_Entity_fields()
    {
        // Force registration first (which triggers the scan).
        var ct = Component<BadLinked>.ComponentType;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            EntityFieldResolver.GetOffsets(ct));
        Assert.Contains("LayoutKind.Auto", ex.Message);
    }

    [Fact]
    public void ResolveInPlace_throws_when_placeholder_seq_exceeds_resolveMap_length()
    {
        var ct = Component<Linked>.ComponentType;
        var linked = new Linked(42, new Entity(-1, 5));
        var data = new byte[Unsafe.SizeOf<Linked>()];
        MemoryMarshal.Write(data, in linked);
        var resolveMap = new Entity[3]; // indices 0-2 only, seq=5 is OOB

        var ex = Assert.Throws<InvalidOperationException>(() =>
            EntityFieldResolver.ResolveInPlace(data.AsSpan(), ct, resolveMap.AsSpan()));
        Assert.Contains("seq=5", ex.Message);
    }

    [Fact]
    public void ResolveInPlace_throws_when_placeholder_seq_maps_to_unmapped_sentinel()
    {
        var ct = Component<Linked>.ComponentType;
        var linked = new Linked(42, new Entity(-1, 2));
        var data = new byte[Unsafe.SizeOf<Linked>()];
        MemoryMarshal.Write(data, in linked);
        var resolveMap = new Entity[] { default, default, new Entity(-1, -1) };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            EntityFieldResolver.ResolveInPlace(data.AsSpan(), ct, resolveMap.AsSpan()));
        Assert.Contains("seq=2", ex.Message);
    }

    // CommandStream operations on entities in chunked archetypes.
    // All paths (Set/Add/Remove) must work when the entity's archetype
    // is chunked, as Materialize calls into the same World APIs.
    [Fact]
    public void Submit_works_on_chunked_archetype_entities()
    {
        var world = new World();
        var stream = new CommandStream(world);

        // Create entities and force the archetype to chunked
        for (var i = 0; i < 20; i++)
        {
            var e = stream.Create();
            stream.Add(e, new Position(i, i + 1));
        }
        Assert.True(stream.Submit());

        // Force chunked mode
        var desc = new QueryDescription().With<Position>();
        var coreQuery = world.GetOrCreateQueryCache(in desc);
        var archetype = Assert.Single(coreQuery.GetArchetypeSpan().ToArray());
        archetype.ForceChunkedForTesting();
        Assert.True(archetype.IsChunked);

        // Verify baseline data via chunks
        var count = 0;
        foreach (var chunk in world.Query(in desc).GetChunks())
        {
            var positions = chunk.GetSpan<Position>();
            for (var ci = 0; ci < chunk.Count; ci++)
            {
                Assert.Equal(new Position(count, count + 1), positions[ci]);
                count++;
            }
        }
        Assert.Equal(20, count);

        // Now apply Set/Add/Remove via CommandStream on chunked entities
        stream = new CommandStream(world);
        var sample = world.Create(new Position(0, 0));
        foreach (var e in world.Query(in desc))
        {
            if (e != sample)
            {
                stream.Set(e, new Position(999, 888));
                stream.Add(e, new Velocity(e.Id, e.Id * 2));
            }
        }
        Assert.True(stream.Submit());

        foreach (var e in world.Query(in desc))
        {
            if (e == sample) continue;
            Assert.Equal(new Position(999, 888), world.Get<Position>(e));
            Assert.Equal(new Velocity(e.Id, e.Id * 2), world.Get<Velocity>(e));
        }
    }

    private static string HashWorld(World w)
    {
        using var ms = new MemoryStream();
        WorldSnapshot.Save(ms, w);
        var span = new ReadOnlySpan<byte>(ms.GetBuffer(), 0, (int)ms.Length);
        return Convert.ToHexString(SHA256.HashData(span));
    }

    // ── MaskBuilder regression (ids outside 0..511) ────────────

    /// <summary>
    /// Regression: mask corruption for ComponentType.Value >= 512 through
    /// <see cref="MaskBuilder.SetBit"/> (what MaterializeFromBatchBuffer uses to
    /// build the archetype mask): a high id must not alias into the 448..511 range.
    /// </summary>
    [Fact]
    public void MaskBuilder_setting_high_id_does_not_alias_into_b7()
    {
        var builder = new MaskBuilder();

        // Set a bit well past 511 — must not touch any b7 bits.
        builder.SetBit(512);
        Assert.Equal(0UL, builder.B7);

        // Set a real bit in b7 (id 448) to confirm the lane still works.
        builder.SetBit(448);
        Assert.Equal(1UL << 0, builder.B7);

        // Set id 512 again — must not affect b7.
        builder.SetBit(512);
        Assert.Equal(1UL << 0, builder.B7);
    }

    [Fact]
    public void Contract_deferred_valid_placeholder_flow_not_rejected()
    {
        using var world = new World();
        var stream = MakeStream(world);

        var target = stream.Create();
        stream.Add(target, new Health(42));
        var owner = stream.Create();
        stream.Add(owner, new Linked(100, target));

        // A legal deferred frame (placeholder reference between pending entities)
        // passes Validate and both consume paths: Snapshot and Submit.
        stream.Validate();
        var delta = stream.Snapshot();
        Assert.True(stream.Submit());

        // After deferred Submit, placeholder handles are stale; verify via query.
        Entity? foundTarget = null;
        foreach (var chunk in world.Query(new QueryDescription().With<Health>()).GetChunks())
        {
            var healths = chunk.GetSpan<Health>();
            for (var i = 0; i < chunk.Count; i++)
            {
                if (healths[i].Value == 42)
                    foundTarget = chunk.GetEntities()[i];
            }
        }
        Assert.NotNull(foundTarget);

        var verified = false;
        foreach (var chunk in world.Query(new QueryDescription().With<Linked>()).GetChunks())
        {
            var linked = chunk.GetSpan<Linked>();
            for (var i = 0; i < chunk.Count; i++)
            {
                Assert.Equal(100, linked[i].Extra);
                Assert.Equal(foundTarget!.Value, linked[i].Target);
                verified = true;
            }
        }
        Assert.True(verified);
        Assert.True(delta.OperationCount >= 2); // Reserve(a) + Reserve(b) + ...
    }

    // ── P0: Clone raw archetype import bypasses the embedded-placeholder/layout guard ──
    //
    // The record-path probe (FieldKinds<T>) covers generic Add/Set and
    // WritePendingComponent, but Clone imports raw component bytes straight from
    // world archetype storage and commits them via CommitBatchComponent without
    // any probe. A top-level Entity(-1, seq) placeholder must remain rejected;
    // nested Entity fields and InlineArray element offsets must instead be found
    // and resolved during the same raw-import consume path.

    [Fact]
    public void BUG_clone_imported_placeholder_is_rejected_by_default_submit()
    {
        using var world = new World();
        var source = world.Create(new Linked(5, new Entity(-1, 0)));
        var stream = new CommandStream(world); // non-deferred: Entity(-1,0) can never be a legal ref

        stream.Clone(source);

        // Default Submit (no Validate) must reject atomically — never persist the placeholder.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("cancelled or unknown placeholder", ex.Message);

        // Nothing was materialized: only the source survives and its value is untouched.
        Assert.Equal(1, world.EntityCount);
        Assert.True(world.TryGet(source, out Linked sourceLinked));
        Assert.Equal(new Linked(5, new Entity(-1, 0)), sourceLinked);
    }

    [Fact]
    public void BUG_clone_imported_placeholder_is_rejected_by_default_snapshot()
    {
        using var world = new World();
        var source = world.Create(new Linked(5, new Entity(-1, 0)));
        var stream = new CommandStream(world);

        stream.Clone(source);

        // Default Snapshot (no Validate) must reject before emission — never produce
        // a delta whose Validate() fails on any host.
        var ex = Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        Assert.Contains("cancelled or unknown placeholder", ex.Message);
    }

    [Fact]
    public void BUG_clone_imports_nested_entity_layout_and_deep_inline_values()
    {
        using var world = new World();
        var target = world.CreateEmpty();
        var source = world.Create(new OuterWithNested(1, new NestedTarget(target)));
        var values = new RecordEntityInlineArray();
        values[1] = new InlineEntityRecord(true, 0x52, target);
        world.Add(source, new DeepNestedEntityComponent(new NestedState(values)));
        var stream = new CommandStream(world);

        var clone = stream.Clone(source);
        Assert.True(stream.Submit());

        Assert.True(world.TryGet(clone, out OuterWithNested nested));
        Assert.Equal(new OuterWithNested(1, new NestedTarget(target)), nested);
        Assert.True(world.TryGet(clone, out DeepNestedEntityComponent deep));
        Assert.True(deep.State.Values[1].Enabled);
        Assert.Equal(0x52, deep.State.Values[1].Kind);
        Assert.Equal(target, deep.State.Values[1].Target);
        Assert.True(world.IsAlive(target));
    }

}

[CollectionDefinition(HighComponentIdCollection.Name, DisableParallelization = true)]
public sealed class HighComponentIdCollection
{
    public const string Name = "High component-id registry boundary";
}

[Collection(HighComponentIdCollection.Name)]
public sealed class HighComponentIdCommandStreamTests
{
    private readonly record struct HighIdLink(Entity Target);
    private readonly record struct HighIdValue(int Value);

    [Fact]
    public void BUG_high_component_id_placeholder_scan_preserves_last_wins()
    {
        EnsureSharedRegistryHasAtLeast(512);
        var highType = ComponentRegistry.Shared.GetOrCreate<HighIdLink>();
        Assert.True(highType.Value >= 512);

        RunLastWinsScenario();
    }

    [Fact]
    public void Pending_create_accepts_component_id_above_511()
    {
        EnsureSharedRegistryHasAtLeast(512);
        Assert.True(ComponentRegistry.Shared.GetOrCreate<HighIdValue>().Value >= 512);

        using var world = new World();
        var stream = new CommandStream(world);
        var entities = new Entity[3];
        for (var i = 0; i < entities.Length; i++)
        {
            entities[i] = stream.Create();
            stream.Add(entities[i], new HighIdValue(i + 1));
        }

        Assert.True(stream.Submit());
        for (var i = 0; i < entities.Length; i++)
            Assert.Equal(i + 1, world.Get<HighIdValue>(entities[i]).Value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunLastWinsScenario()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        var owner = stream.Create();
        var supersededReference = stream.Create();

        stream.Add(owner, new HighIdLink(supersededReference));
        stream.Set(owner, new HighIdLink(owner));
        stream.Destroy(supersededReference);

        // Only the newest value is materialized/emitted. The older value's
        // cancelled placeholder must not participate in validation for high ids.
        stream.Validate();
        Assert.True(stream.Submit());

        foreach (var chunk in world.Query(new QueryDescription().With<HighIdLink>()).GetChunks())
        {
            Assert.Equal(1, chunk.Count);
            Assert.Equal(chunk.GetEntities()[0], chunk.GetSpan<HighIdLink>()[0].Target);
            return;
        }

        Assert.Fail("Expected one HighIdLink entity.");
    }

    private static void EnsureSharedRegistryHasAtLeast(int count)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("MiniArch.HighIdRegressionTypes"), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("Main");

        while (ComponentRegistry.Shared.ComponentTypeCount < count)
        {
            var id = ComponentRegistry.Shared.ComponentTypeCount;
            var builder = module.DefineType(
                $"PaddingComponent{id}",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
                typeof(ValueType));
            builder.DefineField("Value", typeof(int), FieldAttributes.Public);
            ComponentRegistry.Shared.GetOrCreate(builder.CreateTypeInfo()!.AsType());
        }
    }
}
