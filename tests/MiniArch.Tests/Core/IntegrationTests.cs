namespace MiniArchTests.Core;

public sealed class IntegrationTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);

    [Fact]
    public void Entity_can_move_between_archetypes_and_be_queried_with_final_values()
    {
        var world = new World();
        var entity = world.CreateEmpty();

        world.Add(entity, new Position(1, 2));
        world.Add(entity, new Velocity(3, 4));
        world.Set(entity, new Position(9, 9));
        world.Remove<Velocity>(entity);

        Assert.True(world.Has<Position>(entity));
        Assert.False(world.Has<Velocity>(entity));
        Assert.Equal(new Position(9, 9), world.Get<Position>(entity));

        var matched = new List<Entity>();
        foreach (var e in world.Query(new QueryDescription().With<Position>()))
            matched.Add(e);
        Assert.Equal(new[] { entity }, matched);

        // The {Position, Velocity} archetype the entity left also matches, empty.
        var chunks = world.Query(new QueryDescription().With<Position>()).GetChunks();
        var nonEmpty = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.Count == 0)
                continue;
            nonEmpty++;
            Assert.Equal(new Position(9, 9), chunk.GetSpan<Position>()[0]);
        }
        Assert.Equal(1, nonEmpty);
    }
}
