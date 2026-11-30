using MiniArch.Core;
using MiniQueryCache = MiniArch.Core.QueryCache;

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

        var positionId = ComponentRegistry.Shared.GetOrCreate<Position>();
        var description = new QueryDescription().With<Position>();
        var query = world.GetOrCreateQueryCache(in description);

        Assert.True(world.TryGetLocation(entity, out var location));
        Assert.Equal(1, location.Archetype!.Signature.Count);
        Assert.Contains(positionId, location.Archetype.Signature.AsSpan().ToArray());

        Assert.Equal(2, query.GetArchetypeSpan().Length);
        // Both matching archetypes contribute a chunk (one empty, one with 1 entity).
        Assert.Single(query.GetArchetypeSpan().ToArray(), c => c.EntityCount == 1);

        Assert.Equal(entity, location.Archetype.GetEntity(location.RowIndex));
        Assert.Equal(new Position(9, 9), location.Archetype.GetComponentAt<Position>(location.Archetype.GetComponentIndex(positionId), location.RowIndex));
    }
}

