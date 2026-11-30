using MiniArch.Core;

namespace MiniArchTests.Core;

public sealed class ChunkColumnIndexTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);
    private readonly record struct Health(int Value);

    [Fact]
    public void TryGetSpan_returns_the_component_rows_of_a_flat_chunk()
    {
        using var world = new World();
        world.Create(new Position(1, 2), new Velocity(3, 4));
        var chunks = world.Query(new QueryDescription().With<Position>()).GetChunks();
        var chunk = Assert.Single(chunks.ToArray());

        Assert.True(chunk.TryGetSpan<Position>(out var positions));
        Assert.Equal(new Position(1, 2), Assert.Single(positions.ToArray()));
        Assert.False(chunk.TryGetSpan<Health>(out var missing));
        Assert.True(missing.IsEmpty);
    }

    [Fact]
    public void TryGetSpan_returns_the_component_rows_of_each_segment()
    {
        using var world = new World();
        var first = world.Create(new Position(1, 2), new Velocity(3, 4));
        var archetype = world.GetOrCreateQueryCache(new QueryDescription().With<Position>()).GetArchetypeSpan()[0];
        archetype.ForceChunkedForTesting();
        archetype.AddSegmentForTesting();
        world.Create(new Position(5, 6), new Velocity(7, 8));

        var chunks = world.Query(new QueryDescription().With<Position>()).GetChunks();
        Assert.Equal(2, chunks.Length);

        Assert.True(chunks[0].TryGetSpan<Velocity>(out var velocities));
        Assert.Equal(new[] { new Velocity(3, 4), new Velocity(7, 8) }, velocities.ToArray());
        Assert.True(chunks[1].TryGetSpan<Velocity>(out var emptySegment));
        Assert.True(emptySegment.IsEmpty);
        Assert.False(chunks[0].TryGetSpan<Health>(out _));
        Assert.Equal(first, chunks[0].GetEntities()[0]);
    }

#if !DEBUG
    // GetSpan is unchecked in Release (Debug asserts first): a missing
    // component fails the same way whether the chunk is flat or a segment.
    [Fact]
    public void GetSpan_of_a_missing_component_throws_IndexOutOfRange_in_both_storage_modes()
    {
        using var world = new World();
        world.Create(new Health(1));
        world.Create(new Position(1, 2));
        var description = new QueryDescription().With<Position>();

        var flat = world.Query(in description).GetChunks()[0];
        Assert.Throws<IndexOutOfRangeException>(() => { _ = flat.GetSpan<Health>(); });

        world.GetOrCreateQueryCache(in description).GetArchetypeSpan()[0].ForceChunkedForTesting();
        var segment = world.Query(in description).GetChunks()[0];
        Assert.Throws<IndexOutOfRangeException>(() => { _ = segment.GetSpan<Health>(); });
    }
#endif

    [Fact]
    public void TryGetComponentIndex_SingleComponent_ReturnsSuccess()
    {
        var registry = new ComponentRegistry();
        var position = registry.GetOrCreate<Position>();

        var signature = new Signature(position);
        var archetype = CreateArchetype(signature, new[] { typeof(Position) }, capacity: 4);

        Assert.True(archetype.TryGetComponentIndex(position, out var index));
        Assert.Equal(0, index);
    }

    [Fact]
    public void TryGetComponentIndex_TwoComponents_ReturnsSuccess()
    {
        var registry = new ComponentRegistry();
        var position = registry.GetOrCreate<Position>();
        var velocity = registry.GetOrCreate<Velocity>();

        var signature = new Signature(position, velocity);
        var archetype = CreateArchetype(signature, new[] { typeof(Position), typeof(Velocity) }, capacity: 4);

        Assert.True(archetype.TryGetComponentIndex(position, out var idx0));
        Assert.True(archetype.TryGetComponentIndex(velocity, out var idx1));
        Assert.Equal(0, idx0);
        Assert.Equal(1, idx1);
    }

    [Fact]
    public void TryGetComponentIndex_ThreeComponents_ReturnsSuccess()
    {
        var registry = new ComponentRegistry();
        var position = registry.GetOrCreate<Position>();
        var velocity = registry.GetOrCreate<Velocity>();
        var health = registry.GetOrCreate<Health>();

        var signature = new Signature(position, velocity, health);
        var archetype = CreateArchetype(signature, new[] { typeof(Position), typeof(Velocity), typeof(Health) }, capacity: 4);

        Assert.True(archetype.TryGetComponentIndex(position, out var idx0));
        Assert.True(archetype.TryGetComponentIndex(velocity, out var idx1));
        Assert.True(archetype.TryGetComponentIndex(health, out var idx2));
        Assert.Equal(0, idx0);
        Assert.Equal(1, idx1);
        Assert.Equal(2, idx2);
    }

    [Fact]
    public void TryGetComponentIndex_MissingComponent_ReturnsFailure()
    {
        var registry = new ComponentRegistry();
        var position = registry.GetOrCreate<Position>();
        var velocity = registry.GetOrCreate<Velocity>();

        var signature = new Signature(position, velocity);
        var archetype = CreateArchetype(signature, new[] { typeof(Position), typeof(Velocity) }, capacity: 4);

        var nonExistent = new ComponentType(typeof(NonExistentComponent).GetHashCode());
        Assert.False(archetype.TryGetComponentIndex(nonExistent, out _));
    }

    [Fact]
    public void TryGetComponentIndex_PartialLookupDoesNotAffectOtherResults()
    {
        var registry = new ComponentRegistry();
        var position = registry.GetOrCreate<Position>();
        var velocity = registry.GetOrCreate<Velocity>();

        var signature = new Signature(position, velocity);
        var archetype = CreateArchetype(signature, new[] { typeof(Position), typeof(Velocity) }, capacity: 4);

        var nonExistent = new ComponentType(typeof(NonExistentComponent).GetHashCode());

        Assert.True(archetype.TryGetComponentIndex(position, out var idx0));
        Assert.False(archetype.TryGetComponentIndex(nonExistent, out _));
        Assert.Equal(0, idx0);
    }

    private static Archetype CreateArchetype(Signature signature, Type[] componentTypes, int capacity)
    {
        return new Archetype(signature, componentTypes, capacity: capacity);
    }

    private readonly record struct NonExistentComponent(int Value);
}
