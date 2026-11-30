using MiniArch;
using System.Threading;
using System.Threading.Tasks;

namespace MiniArchTests.UserApi;

public sealed class UserQueryTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);
    private readonly record struct TagA;
    private readonly record struct TagB;
    private readonly record struct SortKey(int Value);

    [Fact]
    public void Description_based_single_component_query_can_be_enumerated_directly_with_foreach()
    {
        var world = new World();
        var description = new QueryDescription().With<Position>();
        var first = world.Create(new Position(1, 2));
        world.CreateEmpty();
        var second = world.Create(new Position(3, 4));

        var seen = new List<(Entity Entity, Position Position)>();
        foreach (var entity in world.Query(in description))
        {
            Assert.True(world.TryGet(entity, out Position position));
            seen.Add((entity, position));
        }

        Assert.Equal(
            new[]
            {
                (first, new Position(1, 2)),
                (second, new Position(3, 4)),
            },
            seen);
    }

    [Fact]
    public void Description_based_dual_component_query_can_be_enumerated_directly_with_foreach()
    {
        var world = new World();
        var description = new QueryDescription().With<Position>().With<Velocity>();
        var first = world.Create(new Position(1, 2), new Velocity(3, 4));
        world.Create(new Position(7, 8));
        var second = world.Create(new Position(5, 6), new Velocity(7, 8));

        var seen = new List<(Entity Entity, Position Position, Velocity Velocity)>();
        foreach (var entity in world.Query(in description))
        {
            Assert.True(world.TryGet(entity, out Position position));
            Assert.True(world.TryGet(entity, out Velocity velocity));
            seen.Add((entity, position, velocity));
        }

        Assert.Equal(
            new[]
            {
                (first, new Position(1, 2), new Velocity(3, 4)),
                (second, new Position(5, 6), new Velocity(7, 8)),
            },
            seen);
    }

    [Fact]
    public void Description_based_query_can_be_enumerated_directly_with_foreach()
    {
        var world = new World();
        var description = new QueryDescription().With<Position>().Without<Velocity>();
        var first = world.Create(new Position(11, 12));
        world.Create(new Position(13, 14), new Velocity(15, 16));

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in description))
        {
            seen.Add(entity);
        }

        Assert.Equal(new[] { first }, seen);
    }

    [Fact]
    public void TryGet_reads_existing_component_without_has_check()
    {
        var world = new World();
        var entity = world.Create(new Position(9, 10));

        var found = world.TryGet(entity, out Position position);

        Assert.True(found);
        Assert.Equal(new Position(9, 10), position);
    }

    [Fact]
    public void IsAlive_forwards_lifecycle_state_through_the_user_facing_world()
    {
        var world = new World();
        var entity = world.Create(new Position(1, 2));

        Assert.True(world.IsAlive(entity));

        world.Destroy(entity);

        Assert.False(world.IsAlive(entity));

        var recycled = world.Create(new Position(3, 4));

        Assert.True(world.IsAlive(recycled));
        Assert.False(world.IsAlive(entity));
    }

    [Fact]
    public void Warming_query_then_repeating_foreach_does_not_allocate()
    {
        var world = new World();
        var description = new QueryDescription().With<Position>().With<Velocity>();
        for (var i = 0; i < 128; i++)
        {
            world.Create(new Position(i, i + 1), new Velocity(i + 2, i + 3));
        }

        var query = world.Query(in description);
        var warmupChecksum = Sum(world, query);
        Assert.NotEqual(0, warmupChecksum);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var checksum = 0;
        for (var iteration = 0; iteration < 200; iteration++)
        {
            checksum += Sum(world, query);
        }

        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.NotEqual(0, checksum);
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void Query_can_order_entities_with_component_comparison()
    {
        var world = new World();
        var description = new QueryDescription().With<Position>();
        var middle = world.Create(new Position(2, 0));
        var first = world.Create(new Position(1, 0));
        var last = world.Create(new Position(3, 0));

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in description).OrderByComponent<Position>(
            (a, b) => a.X.CompareTo(b.X)))
        {
            seen.Add(entity);
        }

        Assert.Equal(new[] { first, middle, last }, seen);
    }

    // BUG: OrderByComponent sorted only the keys, so entities with equal keys
    // came out in physical row order shuffled by an unstable sort: the order
    // depended on storage history although the query contract says it does not.
    [Fact]
    public void BUG_OrderByComponent_ties_do_not_depend_on_storage_history()
    {
        const int n = 100;
        var description = new QueryDescription().With<SortKey>();
        using var plain = new World();
        using var churned = new World();
        var churnedEntities = new Entity[n];
        for (var i = 0; i < n; i++)
        {
            plain.Create(new SortKey(0));
            churnedEntities[i] = churned.Create(new SortKey(0));
        }

        // Same ids, versions and keys; only the row order differs.
        churned.Add(churnedEntities[0], new TagA());
        churned.Remove<TagA>(churnedEntities[0]);

        var expected = Enumerable.Range(0, n).ToArray();
        Assert.Equal(expected, OrderedIdsByKey(plain, description));
        Assert.Equal(expected, OrderedIdsByKey(churned, description));
    }

    // BUG: a loaded world stores rows in id order, so before ties broke by id
    // the same snapshot sorted differently on the source and on the loaded world.
    [Fact]
    public void BUG_OrderByComponent_ties_match_between_source_and_loaded_world()
    {
        var description = new QueryDescription().With<SortKey>();
        using var source = new World();
        var entities = new Entity[10];
        for (var i = 0; i < entities.Length; i++)
            entities[i] = source.Create(new SortKey(i % 2));

        // Moves entity 0 to the last row: rows are no longer in id order.
        source.Add(entities[0], new TagA());
        source.Remove<TagA>(entities[0]);

        using var buffer = new MemoryStream();
        MiniArch.Core.WorldSnapshot.Save(buffer, source);
        buffer.Position = 0;
        using var loaded = MiniArch.Core.WorldSnapshot.Load(buffer);

        var expected = new[] { 0, 2, 4, 6, 8, 1, 3, 5, 7, 9 };
        Assert.Equal(expected, OrderedIdsByKey(source, description));
        Assert.Equal(expected, OrderedIdsByKey(loaded, description));
    }

    // BUG: the "every matched archetype has T" check also looked at empty
    // archetypes. A host that once had an entity without SortKey threw, while a
    // loaded world or a lockstep replica without that empty archetype did not.
    [Fact]
    public void BUG_OrderByComponent_ignores_empty_archetypes_without_the_key()
    {
        var description = new QueryDescription().With<Position>();
        using var source = new World();
        var keyed = source.Create(new Position(1, 1), new SortKey(5));
        var unkeyed = source.Create(new Position(2, 2));
        source.Destroy(unkeyed); // leaves an empty {Position} archetype

        using var buffer = new MemoryStream();
        MiniArch.Core.WorldSnapshot.Save(buffer, source);
        buffer.Position = 0;
        using var loaded = MiniArch.Core.WorldSnapshot.Load(buffer);

        foreach (var world in new[] { source, loaded })
        {
            var ids = new List<int>();
            foreach (var entity in world.Query(in description).OrderByComponent<SortKey>((a, b) => a.Value.CompareTo(b.Value)))
                ids.Add(entity.Id);
            Assert.Equal(new[] { keyed.Id }, ids);
        }

        // A live entity without the key still fails fast.
        source.Create(new Position(3, 3));
        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (var _ in source.Query(in description).OrderByComponent<SortKey>((a, b) => a.Value.CompareTo(b.Value))) { }
        });
    }

    [Fact]
    public void Reenumerating_an_ordered_component_query_does_not_allocate()
    {
        using var world = new World();
        var description = new QueryDescription().With<Position>();
        for (var i = 0; i < 64; i++)
            world.Create(new Position(64 - i, 0));

        var ordered = world.Query(in description).OrderByComponent<Position>(
            static (a, b) => a.X.CompareTo(b.X));
        var warmup = Capture(ordered);
        Assert.Equal(64, warmup.Length);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = 0;
        for (var round = 0; round < 10; round++)
        {
            foreach (var entity in ordered)
                sum += entity.Id;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(10 * (63 * 64 / 2), sum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task Ordered_component_query_can_be_enumerated_concurrently()
    {
        var world = new World();
        var description = new QueryDescription().With<Position>();
        var expected = new List<Entity>();
        var expectedPairs = new List<(Entity Entity, int X)>();
        for (var i = 63; i >= 0; i--)
        {
            var e = world.Create(new Position(i, 0));
            expectedPairs.Add((e, i));
        }
        expectedPairs.Sort((a, b) => a.X.CompareTo(b.X));
        expected.AddRange(expectedPairs.Select(p => p.Entity));

        var ordered = world.Query(in description).OrderByComponent<Position>(
            (a, b) => a.X.CompareTo(b.X));

        var start = new Barrier(9);
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                return Capture(ordered);
            }))
            .ToArray();

        start.SignalAndWait();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, actual => Assert.Equal(expected, actual));
    }

    [Fact]
    public void Ordered_component_query_in_comparison_does_not_corrupt_outer_sort()
    {
        // Regression: a shared mutable comparer let an inner sort (triggered
        // from the outer sort's comparison callback) overwrite the outer
        // sort's comparison, producing wrong order in the outer sort.
        var world = new World();
        var desc = new QueryDescription().With<Position>();
        // Entities with X = 0, 1, 2, 3, 4, 5 (creation order is reversed
        // so the sort is non-trivial).
        for (var i = 5; i >= 0; i--)
            world.Create(new Position(i, 0));

        var innerVerified = false;
        var outerEntities = new List<Entity>();

        foreach (var entity in world.Query(in desc).OrderByComponent<Position>(
            (a, b) =>
            {
                if (!innerVerified)
                {
                    innerVerified = true;
                    // Inner sort by X descending — must produce correct order
                    // (5,4,3,2,1,0) even though the outer sort's comparer is
                    // mid-execution.
                    var inner = new List<Entity>();
                    foreach (var e in world.Query(in desc).OrderByComponent<Position>(
                        (x, y) => y.X.CompareTo(x.X)))
                    {
                        inner.Add(e);
                    }

                    Assert.Equal(6, inner.Count);
                    for (var j = 1; j < inner.Count; j++)
                        Assert.True(
                            world.Get<Position>(inner[j - 1]).X >= world.Get<Position>(inner[j]).X,
                            $"Inner sort out of order at index {j - 1}/{j}");
                }

                return a.Y.CompareTo(b.Y);
            }))
        {
            outerEntities.Add(entity);
        }

        // Outer sort must not have been corrupted: all 6 entities are present.
        Assert.Equal(6, outerEntities.Count);

        // Also verify: inner sort result independently.
        var standalone = new List<Entity>();
        foreach (var e in world.Query(in desc).OrderByComponent<Position>(
            (x, y) => y.Y.CompareTo(x.Y)))
        {
            standalone.Add(e);
        }

        Assert.Equal(6, standalone.Count);
        Assert.Equal(standalone, outerEntities);
    }

    [Fact]
    public void Exact_query_matches_only_exact_archetype()
    {
        var world = new World();
        var desc = new QueryDescription().With<Position>().Exact();

        var onlyPosition = world.Create(new Position(1, 2));
        var positionAndVelocity = world.Create(new Position(3, 4), new Velocity(5, 6));

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in desc))
            seen.Add(entity);

        Assert.Single(seen);
        Assert.Equal(onlyPosition, seen[0]);
    }

    [Fact]
    public void Exact_query_with_multi_component_matches_only_that_combination()
    {
        var world = new World();
        var desc = new QueryDescription().With<Position>().With<Velocity>().Exact();

        var both = world.Create(new Position(1, 2), new Velocity(3, 4));
        world.Create(new Position(5, 6));                 // only Position
        world.Create(new Position(7, 8), new Velocity(9, 10), new TagA()); // extra component

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in desc))
            seen.Add(entity);

        Assert.Single(seen);
        Assert.Equal(both, seen[0]);
    }

    [Fact]
    public void Exact_query_without_still_works()
    {
        var world = new World();
        var desc = new QueryDescription().With<Position>().Without<Velocity>().Exact();

        var onlyPosition = world.Create(new Position(1, 2));
        world.Create(new Position(3, 4), new Velocity(5, 6));

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in desc))
            seen.Add(entity);

        Assert.Single(seen);
        Assert.Equal(onlyPosition, seen[0]);
    }

    [Fact]
    public void Exact_query_ignores_with_any()
    {
        var world = new World();
        var desc = new QueryDescription().With<Position>().WithAny<TagA>().WithAny<TagB>().Exact();

        var onlyPosition = world.Create(new Position(1, 2));
        world.Create(new Position(3, 4), new TagA());
        world.Create(new Position(5, 6), new TagB());

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in desc))
            seen.Add(entity);

        Assert.Single(seen);
        Assert.Equal(onlyPosition, seen[0]);
    }

    [Fact]
    public void Exact_empty_description_matches_only_empty_archetype()
    {
        var world = new World();
        var desc = new QueryDescription().Exact();

        var empty = world.CreateEmpty();
        world.Create(new Position(1, 2));

        var seen = new List<Entity>();
        foreach (var entity in world.Query(in desc))
            seen.Add(entity);

        Assert.Single(seen);
        Assert.Equal(empty, seen[0]);
    }

    private static int Sum(World world, Query query)
    {
        var total = 0;
        foreach (var entity in query)
        {
            total += entity.Id;
            if (world.TryGet(entity, out Position position))
            {
                total += position.X;
            }

            if (world.TryGet(entity, out Velocity velocity))
            {
                total += velocity.Y;
            }
        }

        return total;
    }

    private static Entity[] Capture(OrderedComponentQuery<Position> query)
    {
        var entities = new List<Entity>();
        foreach (var entity in query)
        {
            entities.Add(entity);
        }

        return entities.ToArray();
    }

    private static int[] OrderedIdsByKey(World world, QueryDescription description)
    {
        var ids = new List<int>();
        foreach (var entity in world.Query(in description).OrderByComponent<SortKey>(
            static (a, b) => a.Value.CompareTo(b.Value)))
        {
            ids.Add(entity.Id);
        }

        return ids.ToArray();
    }
}
