namespace MiniArchTests.Core;

public sealed class ArchetypeStatsTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int Dx, int Dy);
    private readonly record struct Health(int Hp);

    [Fact]
    public void GetArchetypeStats_is_empty_for_an_empty_world()
    {
        using var world = new World();

        Assert.Empty(world.GetArchetypeStats());
    }

    [Fact]
    public void GetArchetypeStats_returns_per_archetype_info()
    {
        using var world = new World();
        world.Create(new Position(1, 2));
        world.Create(new Position(1, 2));
        world.Create(new Position(1, 2), new Velocity(3, 4));

        var stats = world.GetArchetypeStats();

        Assert.Equal(2, stats.Length);

        var posOnly = stats.FirstOrDefault(s =>
            s.ComponentTypes.Count == 1 &&
            s.ComponentTypes[0] == typeof(Position));
        var posVel = stats.FirstOrDefault(s =>
            s.ComponentTypes.Count == 2);

        Assert.Equal(2, posOnly.EntityCount);
        Assert.True(posOnly.Capacity >= 2);
        Assert.Equal(1, posVel.EntityCount);
        Assert.True(posVel.Capacity >= 1);
        Assert.Contains(typeof(Velocity), posVel.ComponentTypes);
    }

    [Fact]
    public void GetArchetypeStats_capacity_grows_with_entities()
    {
        using var world = new World(initialArchetypeCapacity: 2);

        // Create 3 entities with same signature, initial archetype capacity is 2 so it must grow
        world.Create(new Position(1, 2));
        world.Create(new Position(1, 2));
        world.Create(new Position(1, 2));

        var stats = world.GetArchetypeStats();

        Assert.Single(stats);
        Assert.Equal(3, stats[0].EntityCount);
        Assert.True(stats[0].Capacity >= 3);
    }

    [Fact]
    public void GetArchetypeStats_entity_counts_sum_to_world_entity_count()
    {
        using var world = new World();
        world.Create(new Position(1, 2));
        world.Create(new Position(1, 2), new Velocity(3, 4));
        world.Destroy(world.Create(new Health(100)));

        var archetypeStats = world.GetArchetypeStats();

        Assert.Equal(3, archetypeStats.Length);
        Assert.Equal(world.EntityCount, archetypeStats.Sum(s => s.EntityCount));
    }

    [Fact]
    public void ArchetypeStats_ComponentTypes_is_defensive_snapshot()
    {
        using var world = new World();
        world.Create(new Position(1, 2));
        world.Create(new Position(3, 4), new Velocity(5, 6));

        var stats = world.GetArchetypeStats();
        var posVelStats = stats.First(s => s.ComponentTypes.Count == 2);

        // Mutate the returned list if it's a mutable array
        if (posVelStats.ComponentTypes is Type[] arr)
        {
            arr[0] = typeof(int);
            arr[1] = typeof(string);
        }

        // Re-read stats: should still report original types
        var stats2 = world.GetArchetypeStats();
        var posVelStats2 = stats2.First(s => s.ComponentTypes.Count == 2);

        Assert.Equal(typeof(Position), posVelStats2.ComponentTypes[0]);
        Assert.Equal(typeof(Velocity), posVelStats2.ComponentTypes[1]);
    }
}
