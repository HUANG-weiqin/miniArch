using MiniArch.Core;
using MiniArch.Diagnostics;

namespace MiniArchTests.Core;

// Row moves on chunked storage: the dense batch-destroy path (CompactRemoveRows
// filling holes in chunk 0 from the last chunk) and World.Clone(Entity) across
// a promotion both go through Archetype.CopyRow between different chunks.
// Batches of at most World.SmallDestroyThreshold handles take the per-entity
// path, so the batch tests here use many more handles.
public sealed class ChunkedRowMoveTests
{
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
    public void Dense_multi_segment_batch_destroy_fills_chunk0_holes_from_the_last_chunk()
    {
        var expected = BuildMultiSegmentWideWorld(out var expectedEntities, out var segmentCapacity);
        var actual = BuildMultiSegmentWideWorld(out var actualEntities, out _);

        // Every 3rd row: R ~ M/3 >= M/5, so the dense CompactRemoveRows path runs.
        var rows = Enumerable.Range(0, expectedEntities.Length).Where(r => r % 3 == 1).ToArray();
        Assert.True(rows.Length > World.SmallDestroyThreshold);
        Assert.False((long)rows.Length * 5 < expectedEntities.Length);
        var survivorsAfter = expectedEntities.Length - rows.Length;
        Assert.True(survivorsAfter <= segmentCapacity, "tail survivors must move into chunk 0");

        foreach (var row in rows)
        {
            if (expected.IsAlive(expectedEntities[row]))
                expected.Destroy(expectedEntities[row]);
        }

        actual.Destroy(rows.Select(row => actualEntities[row]).ToArray());

        AssertWorldsIdentical(expected, actual);
        AssertWideValues(actual, actualEntities, rows);
    }

    [Fact]
    public void Clone_of_a_chunk0_entity_that_promotes_storage_copies_every_column()
    {
        var world = new World(entityCapacity: 1);
        var first = CreateWideEntity(world, 0);
        Assert.True(world.TryGetLocation(first, out var info));
        var archetype = info.Archetype!;
        var segmentCapacity = archetype.SegmentCapacity;
        world.EnsureCapacity(segmentCapacity + 1);
        var entities = new Entity[segmentCapacity];
        entities[0] = first;
        for (var i = 1; i < segmentCapacity; i++)
            entities[i] = CreateWideEntity(world, i);

        var source = entities[5];
        var clone = world.Clone(source);

        Assert.True(world.TryGetLocation(clone, out var cloneInfo));
        Assert.Equal(segmentCapacity, cloneInfo.RowIndex);
        Assert.True(cloneInfo.Archetype!.IsChunked);
        AssertWide(world, clone, 5);
        AssertWide(world, source, 5);
    }

    private static void AssertWideValues(World world, Entity[] entities, int[] destroyedRows)
    {
        var destroyed = destroyedRows.ToHashSet();
        for (var i = 0; i < entities.Length; i++)
        {
            if (destroyed.Contains(i))
            {
                Assert.False(world.IsAlive(entities[i]));
                continue;
            }

            AssertWide(world, entities[i], i);
        }
    }

    private static void AssertWide(World world, Entity entity, int value)
    {
        Assert.Equal(value + 1, world.Get<C1>(entity).Value);
        Assert.Equal(value + 2, world.Get<C2>(entity).Value);
        Assert.Equal(value + 3, world.Get<C3>(entity).Value);
        Assert.Equal(value + 4, world.Get<C4>(entity).Value);
        Assert.Equal(value + 5, world.Get<C5>(entity).Value);
        Assert.Equal(value + 6, world.Get<C6>(entity).Value);
        Assert.Equal(value + 7, world.Get<C7>(entity).Value);
        Assert.Equal(value + 8, world.Get<C8>(entity).Value);
        Assert.Equal(value + 9, world.Get<C9>(entity).Value);
        Assert.Equal(value + 10, world.Get<C10>(entity).Value);
        Assert.Equal(value + 11, world.Get<C11>(entity).Value);
        Assert.Equal(value + 12, world.Get<C12>(entity).Value);
        Assert.Equal(value + 13, world.Get<C13>(entity).Value);
        Assert.Equal(value + 14, world.Get<C14>(entity).Value);
        Assert.Equal(value + 15, world.Get<C15>(entity).Value);
        Assert.Equal(value + 16, world.Get<C16>(entity).Value);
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

    private static void AssertWorldsIdentical(World expected, World actual)
    {
        Assert.True(WorldValidator.Validate(expected).IsValid);
        var validation = WorldValidator.Validate(actual);
        Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Issues));
        var diff = WorldDiff.Compare(expected, actual);
        Assert.True(diff.AreIdentical, $"Entity diffs: {diff.EntityDiffs.Count}");
        Assert.Equal(expected.CanonicalChecksum(), actual.CanonicalChecksum());
    }
}
