using System.Runtime.ExceptionServices;
using MiniArch.Core;
using MiniArch.Diagnostics;
using MiniArch.Tests.Core.TestSupport;
using MiniQueryCache = MiniArch.Core.QueryCache;

namespace MiniArchTests.Core;

public sealed class WorldLifecycleTests
{
    private readonly record struct ByteTag(byte Value);
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);
    private readonly record struct C1(int Value);
    private readonly record struct C2(int Value);
    private readonly record struct C3(int Value);
    private readonly record struct C4(int Value);
    private readonly record struct C5(int Value);
    private readonly record struct C6(int Value);
    private readonly record struct C7(int Value);
    private readonly record struct C8(int Value);
    private readonly record struct C9(int Value);
    private readonly record struct C10(int Value);
    private readonly record struct C11(int Value);
    private readonly record struct C12(int Value);
    private readonly record struct C13(int Value);
    private readonly record struct C14(int Value);
    private readonly record struct C15(int Value);
    private readonly record struct C16(int Value);

    [Fact]
    public void BUG_single_byte_archetype_grows_past_initial_capacity()
    {
        using var world = new World(initialArchetypeCapacity: 128);
        var entities = new Entity[129];

        for (var i = 0; i < entities.Length; i++)
            entities[i] = world.Create((byte)i);

        Assert.Equal(entities.Length, world.EntityCount);
        for (var i = 0; i < entities.Length; i++)
            Assert.Equal((byte)i, world.Get<byte>(entities[i]));

        var validation = WorldValidator.Validate(world);
        Assert.True(validation.IsValid, validation.ToString());
    }

    [Fact]
    public void BUG_bool_archetype_grows_past_initial_capacity()
    {
        using var world = new World(initialArchetypeCapacity: 128);
        var entities = new Entity[129];

        for (var i = 0; i < entities.Length; i++)
            entities[i] = world.Create((i & 1) == 0);

        Assert.Equal(entities.Length, world.EntityCount);
        for (var i = 0; i < entities.Length; i++)
            Assert.Equal((i & 1) == 0, world.Get<bool>(entities[i]));

        var validation = WorldValidator.Validate(world);
        Assert.True(validation.IsValid, validation.ToString());
    }

    [Fact]
    public void BUG_single_byte_tag_archetype_grows_past_initial_capacity()
    {
        using var world = new World(initialArchetypeCapacity: 128);
        var entities = new Entity[129];

        for (var i = 0; i < entities.Length; i++)
            entities[i] = world.Create(new ByteTag((byte)i));

        Assert.Equal(entities.Length, world.EntityCount);
        for (var i = 0; i < entities.Length; i++)
            Assert.Equal(new ByteTag((byte)i), world.Get<ByteTag>(entities[i]));

        var validation = WorldValidator.Validate(world);
        Assert.True(validation.IsValid, validation.ToString());
    }

    [Fact]
    public void Create_returns_a_valid_entity()
    {
        var world = new World();

        var entity = world.CreateEmpty();

        Assert.True(entity.IsValid);
        Assert.Equal(1, entity.Version);
        Assert.True(world.IsAlive(entity));
        Assert.True(world.TryGetLocation(entity, out var info));
        Assert.Equal(entity.Version, info.Version);
    }

    [Fact]
    public void Destroy_recycles_ids_safely()
    {
        var world = new World();
        var first = world.CreateEmpty();

        world.Destroy(first);
        var second = world.CreateEmpty();

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Version, second.Version);
    }

    [Fact]
    public void Destroy_marks_the_entity_not_alive()
    {
        var world = new World();
        var entity = world.CreateEmpty();

        world.Destroy(entity);

        Assert.False(world.IsAlive(entity));
    }

    [Fact]
    public void Version_mismatch_makes_stale_entities_invalid()
    {
        var world = new World();
        var first = world.CreateEmpty();

        world.Destroy(first);
        var second = world.CreateEmpty();

        Assert.False(world.IsAlive(first));
        Assert.False(world.TryGetLocation(first, out _));
        Assert.True(world.IsAlive(second));
        Assert.True(world.TryGetLocation(second, out _));
    }

    [Fact]
    public void Entity_metadata_points_to_the_current_archetype_and_chunk_position()
    {
        var world = new World();
        var entity = world.CreateEmpty();

        world.Add(entity, new Position(1, 2));
        world.Add(entity, new Velocity(3, 4));

        Assert.True(world.TryGetLocation(entity, out var info));
        var positionId = ComponentRegistry.Shared.GetOrCreate<Position>();
        var velocityId = ComponentRegistry.Shared.GetOrCreate<Velocity>();
        Assert.Contains(positionId, info.Archetype!.Signature.AsSpan().ToArray());
        Assert.Contains(velocityId, info.Archetype.Signature.AsSpan().ToArray());
        Assert.Equal(0, info.RowIndex);
    }

    [Fact]
    public void Create_with_components_places_entity_directly_into_final_archetype_without_intermediate_archetypes()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2), new Velocity(3, 4));
        var positionId = ComponentRegistry.Shared.GetOrCreate<Position>();
        var velocityId = ComponentRegistry.Shared.GetOrCreate<Velocity>();

        Assert.True(world.TryGetLocation(entity, out var info));
        Assert.Equal(2, info.Archetype!.Signature.Count);
        Assert.Contains(positionId, info.Archetype.Signature.AsSpan().ToArray());
        Assert.Contains(velocityId, info.Archetype.Signature.AsSpan().ToArray());

        Assert.Equal(new Position(1, 2), info.Archetype.GetComponentAt<Position>(info.Archetype.GetComponentIndex(positionId), info.RowIndex));
        Assert.Equal(new Velocity(3, 4), info.Archetype.GetComponentAt<Velocity>(info.Archetype.GetComponentIndex(velocityId), info.RowIndex));

        var positionQuery = CreateQuery<Position>(world);
        var matchedArchetypes = positionQuery.GetArchetypeSpan().ToArray();
        Assert.Single(matchedArchetypes);
        Assert.Same(info.Archetype, matchedArchetypes[0]);
    }

    [Fact]
    public void BUG_Create_duplicate_component_types_throws_before_world_mutation()
    {
        using var world = new World();

        Assert.Throws<InvalidOperationException>(
            () => world.Create(new Position(1, 2), new Position(3, 4)));

        Assert.Equal(0, world.EntityCount);
    }

    [Fact]
    public void Create_supports_up_to_sixteen_components_without_intermediate_archetypes()
    {
        var world = new World();
        var entity = world.Create(
            new C1(1), new C2(2), new C3(3), new C4(4),
            new C5(5), new C6(6), new C7(7), new C8(8),
            new C9(9), new C10(10), new C11(11), new C12(12),
            new C13(13), new C14(14), new C15(15), new C16(16));
        var c1 = ComponentRegistry.Shared.GetOrCreate<C1>();
        var c16 = ComponentRegistry.Shared.GetOrCreate<C16>();

        Assert.True(world.TryGetLocation(entity, out var info));
        Assert.Equal(16, info.Archetype!.Signature.Count);

        Assert.Equal(new C1(1), info.Archetype.GetComponentAt<C1>(info.Archetype.GetComponentIndex(c1), info.RowIndex));
        Assert.Equal(new C16(16), info.Archetype.GetComponentAt<C16>(info.Archetype.GetComponentIndex(c16), info.RowIndex));

        var matchedArchetypes = CreateQuery<C1>(world).GetArchetypeSpan().ToArray();
        Assert.Single(matchedArchetypes);
        Assert.Same(info.Archetype, matchedArchetypes[0]);
    }

    [Fact]
    public void EnsureCapacity_grows_entity_storage_before_creation()
    {
        var world = new World();

        world.EnsureCapacity(256);

        Assert.True(world.EntityCapacity >= 256);
    }

    [Fact]
    public void Pre_sized_world_can_create_many_valid_entities()
    {
        var world = new World();
        world.EnsureCapacity(512);

        Entity last = default;
        for (var i = 0; i < 512; i++)
        {
            last = world.CreateEmpty();
        }

        Assert.Equal(512, world.EntityCapacity);
        Assert.True(last.IsValid);
        Assert.True(world.TryGetLocation(last, out var info));
        Assert.Equal(last.Version, info.Version);
    }

    [Fact]
    public void Default_world_keeps_dense_component_rows_in_one_chunk()
    {
        var world = new World();

        for (var i = 0; i < 256; i++)
        {
            world.Create(new Position(i, i + 1), new Velocity(i + 2, i + 3));
        }

        var chunks = CreateQuery<Position, Velocity>(world).GetChunkViewSpan();

        Assert.Equal(1, chunks.Length);
        Assert.Equal(256, chunks[0].Count);
    }

    // The initial archetype capacity sizes the first allocation only; chunk
    // size comes from component sizes, so outgrowing it does not split a chunk.
    [Fact]
    public void Outgrowing_the_initial_archetype_capacity_keeps_one_chunk()
    {
        var world = new World(initialArchetypeCapacity: 4);

        for (var i = 0; i < 5; i++)
        {
            world.Create(new Position(i, i + 1), new Velocity(i + 2, i + 3));
        }

        var chunks = CreateQuery<Position, Velocity>(world).GetChunkViewSpan();

        Assert.Equal(1, chunks.Length);
        Assert.Equal(5, chunks[0].Count);
    }

    private static MiniQueryCache CreateQuery<T>(World world) where T : unmanaged
    {
        var description = new QueryDescription().With<T>();
        return world.GetOrCreateQueryCache(in description);
    }

    private static MiniQueryCache CreateQuery<T1, T2>(World world) where T1 : unmanaged where T2 : unmanaged
    {
        var description = new QueryDescription().With<T1>().With<T2>();
        return world.GetOrCreateQueryCache(in description);
    }

    [Fact]
    public void DestroyMany_matches_guarded_for_destroy_by_checksum_diff_and_validator()
    {
        var expected = BuildDestroyProofWorld(out var expectedEntities);
        var actual = BuildDestroyProofWorld(out var actualEntities);

        var expectedInput = BuildDestroyManyProofInput(expectedEntities);
        var actualInput = BuildDestroyManyProofInput(actualEntities);

        foreach (var entity in expectedInput)
        {
            if (expected.IsAlive(entity))
                expected.Destroy(entity);
        }

        actual.Destroy(actualInput);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void BUG_Destroy_small_aliasing_entity_span_consumes_original_handles()
    {
        using var world = new World();
        var first = world.Create(new Position(1, 1));
        var second = world.Create(new Position(2, 2));
        var third = world.Create(new Position(3, 3));
        var query = world.Query(new QueryDescription().With<Position>());
        var chunks = query.GetChunks();
        Assert.Equal(1, chunks.Length);

        world.Destroy(chunks[0].GetEntities());

        Assert.Equal(0, world.EntityCount);
        Assert.False(world.IsAlive(first));
        Assert.False(world.IsAlive(second));
        Assert.False(world.IsAlive(third));
    }

    [Fact]
    public void DestroyMany_full_archetype_clear_matches_loop_and_reuses_same_ids()
    {
        var expected = BuildFlatPositionWorld(out var expectedPositions);
        var actual = BuildFlatPositionWorld(out var actualPositions);

        foreach (var entity in expectedPositions)
            expected.Destroy(entity);

        actual.Destroy(actualPositions);

        AssertWorldsIdentical(expected, actual);

        var expectedRecreated = new Entity[expectedPositions.Length];
        var actualRecreated = new Entity[actualPositions.Length];
        for (var i = 0; i < expectedRecreated.Length; i++)
        {
            expectedRecreated[i] = expected.Create(new Position(i, -i));
            actualRecreated[i] = actual.Create(new Position(i, -i));
        }

        Assert.Equal(expectedRecreated, actualRecreated);
        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void DestroyMany_chunked_partial_archetype_matches_loop_checksum()
    {
        var expected = BuildChunkedPositionWorld(out var expectedPositions);
        var actual = BuildChunkedPositionWorld(out var actualPositions);

        var expectedInput = new[]
        {
            expectedPositions[1], expectedPositions[4], expectedPositions[7], expectedPositions[10]
        };
        var actualInput = new[]
        {
            actualPositions[1], actualPositions[4], actualPositions[7], actualPositions[10]
        };

        foreach (var entity in expectedInput)
            expected.Destroy(entity);

        actual.Destroy(actualInput);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void DestroyMany_multi_segment_partial_archetype_matches_loop_checksum()
    {
        var expected = BuildMultiSegmentWideWorld(out var expectedEntities, out var segmentCapacity);
        var actual = BuildMultiSegmentWideWorld(out var actualEntities, out var actualSegmentCapacity);
        Assert.Equal(segmentCapacity, actualSegmentCapacity);

        var rows = new[]
        {
            1,
            segmentCapacity - 1,
            segmentCapacity,
            segmentCapacity + 1,
            expectedEntities.Length - 2
        };

        var expectedInput = rows.Select(row => expectedEntities[row]).ToArray();
        var actualInput = rows.Select(row => actualEntities[row]).ToArray();

        foreach (var entity in expectedInput)
            expected.Destroy(entity);

        actual.Destroy(actualInput);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void Destroy_query_matches_materialized_query_destroy_loop()
    {
        var expected = BuildDestroyProofWorld(out _);
        var actual = BuildDestroyProofWorld(out _);
        var description = new QueryDescription().With<Position>();

        DestroyEachMatching(expected, in description);
        actual.Destroy(in description);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void Destroy_query_multi_segment_archetype_matches_materialized_loop()
    {
        var expected = BuildMultiSegmentWideWorld(out _, out _);
        var actual = BuildMultiSegmentWideWorld(out _, out _);
        var description = new QueryDescription().With<C1>();

        DestroyEachMatching(expected, in description);
        actual.Destroy(in description);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void Destroy_query_preserves_survivors_and_matches_materialized_loop()
    {
        var expected = new World(entityCapacity: 64);
        var actual = new World(entityCapacity: 64);
        var desc = new QueryDescription().With<Position>();

        // Entities with Position (will be destroyed).
        for (var i = 0; i < 30; i++)
        {
            expected.Create(new Position(i, i + 1), new Velocity(i + 2, i + 3));
            actual.Create(new Position(i, i + 1), new Velocity(i + 2, i + 3));
        }

        // Survivors without Position.
        for (var i = 0; i < 10; i++)
        {
            expected.Create(new Velocity(i + 100, i + 200));
            actual.Create(new Velocity(i + 100, i + 200));
        }

        DestroyEachMatching(expected, in desc);
        actual.Destroy(in desc);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void Destroy_query_multi_archetype_matches_materialized_loop()
    {
        var expected = new World(entityCapacity: 256);
        var actual = new World(entityCapacity: 256);
        var desc = new QueryDescription().With<Position>();

        for (var arch = 0; arch < 6; arch++)
        {
            for (var i = 0; i < 40; i++)
            {
                var p = new Position(i, i + 1);
                var v = new Velocity(i + 2, i + 3);
                var a = new C1(i + 4);

                switch (arch)
                {
                    case 0: expected.Create(p); actual.Create(p); break;
                    case 1: expected.Create(p, v); actual.Create(p, v); break;
                    case 2: expected.Create(p, a); actual.Create(p, a); break;
                    case 3: expected.Create(p, v, a); actual.Create(p, v, a); break;
                    case 4: expected.Create(p, v, a, new C2(i)); actual.Create(p, v, a, new C2(i)); break;
                    default: expected.Create(v); actual.Create(v); break; // survivor
                }
            }
        }

        DestroyEachMatching(expected, in desc);
        actual.Destroy(in desc);

        AssertWorldsIdentical(expected, actual);
    }

    [Fact]
    public void Destroy_query_allows_id_recycling()
    {
        var world = new World(entityCapacity: 32);
        var desc = new QueryDescription().With<Position>();

        var first = world.Create(new Position(1, 2));
        world.Create(new Position(3, 4));
        world.Destroy(in desc);

        // After destroy, IDs should be recycled.
        var recycled = world.Create(new Position(5, 6));
        Assert.True(recycled.Id <= first.Id + 1,
            $"Expected ID recycling, got {recycled.Id} after first entity had ID {first.Id}");
        Assert.True(world.IsAlive(recycled));
    }

    [Fact]
    public void Destroy_query_with_no_matches_is_noop()
    {
        var world = new World();
        var velocityEntity = world.Create(new Velocity(1, 2));

        var desc = new QueryDescription().With<Position>();
        world.Destroy(in desc); // no match, should not throw

        Assert.True(world.TryGetLocation(velocityEntity, out _));
    }

    [Fact]
    public void Warmed_create_with_components_does_not_allocate_for_archetype_lookup()
    {
        RunOnDedicatedThread(() =>
        {
            const int EntityCount = 256;
            var world = new World(initialArchetypeCapacity: EntityCount + 1, entityCapacity: EntityCount + 1);
            world.EnsureCapacity(EntityCount + 1);
            world.Create(new Position(-1, -1), new Velocity(-2, -2));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < EntityCount; i++)
            {
                world.Create(new Position(i, i + 1), new Velocity(i + 2, i + 3));
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 1024, $"Expected no per-entity archetype lookup allocations, but allocated {allocated} bytes.");
        });
    }

    [Fact]
    public void Warmed_empty_replay_does_not_allocate()
    {
        RunOnDedicatedThread(() =>
        {
            var world = new World();
            var delta = new FrameDelta();
            var stream = new CommandStream(world);
            stream.Replay(delta);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var before = GC.GetAllocatedBytesForCurrentThread();
            stream.Replay(delta);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0, allocated);
        });
    }

    [Fact]
    public void Component_type_is_resolved_via_global_static_cache()
    {
        var ct = Component<Position>.ComponentType;
        Assert.True(ct.IsValid);

        var world = new World();
        var entity = world.Create(new Position(1, 2));
        Assert.True(world.IsAlive(entity));
    }

    private static World BuildDestroyProofWorld(out Entity[] entities)
    {
        var world = new World(initialArchetypeCapacity: 4, entityCapacity: 32);

        var root = world.Create(new Position(1, 10));
        var child = world.Create(new Velocity(2, 20));
        var grandChild = world.Create(new C1(300));
        var sibling = world.Create(new Position(4, 40), new Velocity(4, 400));
        var positionLeaf = world.Create(new Position(5, 50));
        var positionSurvivor = world.Create(new Position(6, 60));
        var velocityLeaf = world.Create(new Velocity(7, 70));
        var unrelatedSurvivor = world.Create(new C2(800));
        var stale = world.Create(new C3(900));

        world.Destroy(stale);

        entities =
        [
            root,
            child,
            grandChild,
            sibling,
            positionLeaf,
            positionSurvivor,
            velocityLeaf,
            unrelatedSurvivor,
            stale
        ];

        return world;
    }

    private static Entity[] BuildDestroyManyProofInput(Entity[] entities)
    {
        return
        [
            entities[1], // mixed archetype input order
            entities[8], // stale/dead handle must be skipped
            entities[4], // position entity batched with others
            entities[0], // another archetype
            entities[1], // duplicate already killed by earlier input
            entities[6], // different archetype
            entities[4]  // duplicate position entity
        ];
    }

    private static World BuildFlatPositionWorld(out Entity[] positions)
    {
        var world = new World(initialArchetypeCapacity: 128, entityCapacity: 64);
        positions = new Entity[32];
        for (var i = 0; i < positions.Length; i++)
            positions[i] = world.Create(new Position(i, i * 10));

        world.Create(new Velocity(100, 200));
        return world;
    }

    private static World BuildChunkedPositionWorld(out Entity[] positions)
    {
        var world = new World(initialArchetypeCapacity: 4, entityCapacity: 32);
        positions = new Entity[12];
        for (var i = 0; i < positions.Length; i++)
            positions[i] = world.Create(new Position(i, i * 10));

        Assert.True(world.TryGetLocation(positions[0], out var info));
        info.Archetype!.ForceChunkedForTesting();
        Assert.True(info.Archetype.IsChunked);
        return world;
    }

    private static World BuildMultiSegmentWideWorld(out Entity[] entities, out int segmentCapacity)
    {
        var world = new World(entityCapacity: 1);
        var first = CreateWideEntity(world, 0);
        Assert.True(world.TryGetLocation(first, out var info));
        var archetype = info.Archetype!;
        segmentCapacity = archetype.SegmentCapacity;

        var count = segmentCapacity + 128;
        world.EnsureCapacity(count);
        entities = new Entity[count];
        entities[0] = first;

        for (var i = 1; i < entities.Length; i++)
            entities[i] = CreateWideEntity(world, i);

        Assert.True(archetype.IsChunked);
        Assert.True(archetype.ChunkCount > 1);
        return world;
    }

    private static Entity CreateWideEntity(World world, int value)
    {
        return world.Create(
            new C1(value + 1), new C2(value + 2), new C3(value + 3), new C4(value + 4),
            new C5(value + 5), new C6(value + 6), new C7(value + 7), new C8(value + 8),
            new C9(value + 9), new C10(value + 10), new C11(value + 11), new C12(value + 12),
            new C13(value + 13), new C14(value + 14), new C15(value + 15), new C16(value + 16));
    }

    /// <summary>Oracle for query destroy: snapshot the matches, then destroy one by one.</summary>
    private static void DestroyEachMatching(World world, in QueryDescription description)
    {
        var targets = new List<Entity>();
        foreach (var entity in world.Query(in description))
            targets.Add(entity);

        foreach (var entity in targets)
        {
            if (world.IsAlive(entity))
                world.Destroy(entity);
        }
    }

    private static void AssertWorldsIdentical(World expected, World actual)
    {
        AssertValidWorld(expected);
        AssertValidWorld(actual);

        var diff = WorldDiff.Compare(expected, actual);
        Assert.True(diff.AreIdentical,
            $"Entity diffs: {diff.EntityDiffs.Count}; free-list diff: {diff.FreeListDiff is not null}");

        var expectedDigest = WorldDigest.Compute(expected);
        var actualDigest = WorldDigest.Compute(actual);
        Assert.Equal(expectedDigest.Occupancy, actualDigest.Occupancy);
        Assert.Equal(expectedDigest.FreeList, actualDigest.FreeList);
        AssertEqualComponentDigests(expectedDigest, actualDigest);

        // Do not compare WorldDigest.Total here: it includes PerArchetype physical
        // row-order hashes. Batched unordered hole-fill remove is allowed to produce a
        // different dense storage order than sequential swap-remove, while the
        // canonical checksum and WorldDiff still prove identical logical state
        // and identical future id reuse through FreeList.

        Assert.Equal(expected.CanonicalChecksum(), actual.CanonicalChecksum());
    }

    private static void AssertEqualComponentDigests(WorldDigestResult expected, WorldDigestResult actual)
    {
        Assert.Equal(expected.PerComponent.Keys.OrderBy(type => type.FullName).ToArray(),
            actual.PerComponent.Keys.OrderBy(type => type.FullName).ToArray());

        foreach (var componentType in expected.PerComponent.Keys)
            Assert.Equal(expected.PerComponent[componentType], actual.PerComponent[componentType]);
    }

    private static void AssertValidWorld(World world)
    {
        var validation = WorldValidator.Validate(world);
        Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Issues));
    }

    [Fact]
    public void GetSingleton_returns_the_single_entity_with_component()
    {
        var world = new World();
        var created = world.Create(new Position(1, 2));

        var singleton = world.GetSingleton<Position>();

        Assert.Equal(created, singleton);
        Assert.Equal(1, world.Get<Position>(singleton).X);
    }

    [Fact]
    public void GetSingleton_finds_entity_in_multi_component_archetype()
    {
        // Regression: the old GetFirst<T> only matched the single-component {T}
        // archetype and silently missed entities in multi-component archetypes.
        // GetSingleton scans all archetypes and must find this entity.
        var world = new World();
        var created = world.Create(new Position(1, 2), new Velocity(3, 4));

        var singleton = world.GetSingleton<Position>();

        Assert.Equal(created, singleton);
    }

    [Fact]
    public void GetSingleton_throws_when_no_entity_has_component()
    {
        var world = new World();

        Assert.Throws<InvalidOperationException>(() => world.GetSingleton<Position>());
    }

    [Fact]
    public void GetSingleton_throws_when_more_than_one_entity_has_component()
    {
        var world = new World();
        world.Create(new Position(1, 2));
        world.Create(new Position(3, 4));

        Assert.Throws<InvalidOperationException>(() => world.GetSingleton<Position>());
    }

    [Fact]
    public void GetSingleton_throws_when_entity_destroyed()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2));
        world.Destroy(entity);

        Assert.Throws<InvalidOperationException>(() => world.GetSingleton<Position>());
    }

    private static void RunOnDedicatedThread(Action action)
    {
        Exception? capturedException = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                capturedException = exception;
            }
        });

        thread.Start();
        thread.Join();

        if (capturedException is not null)
        {
            ExceptionDispatchInfo.Capture(capturedException).Throw();
        }
    }

    [Fact]
    public void TryReleaseReserved_releases_reserved_entity_and_returns_true()
    {
        var world = new World();
        var reserved = world.ReserveEntity();

        var released = world.TryReleaseReserved(reserved);

        Assert.True(released);
        // The id must be back in the free list: the next reserve reuses it.
        var next = world.ReserveEntity();
        Assert.Equal(reserved.Id, next.Id);
        Assert.NotEqual(reserved.Version, next.Version);
    }
    [Fact]
    public void TryReleaseReserved_returns_false_for_alive_entity()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2));

        var released = world.TryReleaseReserved(entity);

        Assert.False(released);
        Assert.True(world.IsAlive(entity));
    }

    [Fact]
    public void TryReleaseReserved_returns_false_for_already_released()
    {
        var world = new World();
        var reserved = world.ReserveEntity();

        var first = world.TryReleaseReserved(reserved);
        var second = world.TryReleaseReserved(reserved);

        Assert.True(first);
        Assert.False(second); // version bumped after first release, no longer matches
    }

    [Fact]
    public void TryReleaseReserved_returns_false_for_destroyed_entity()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2));
        world.Destroy(entity);

        var released = world.TryReleaseReserved(entity);

        Assert.False(released);
    }

}
