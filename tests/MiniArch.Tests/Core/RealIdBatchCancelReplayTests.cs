using MiniArch.Core;

namespace MiniArchTests.Core;

public sealed class RealIdBatchCancelReplayTests
{
    private readonly record struct Value(int X);

    // Destroys every slot in the given order, so the free list order is explicit.
    private static World WorldWithFreeSlots(int count, IEnumerable<int>? destroyOrder = null)
    {
        var world = new World();
        var all = Enumerable.Range(0, count).Select(_ => world.CreateEmpty()).ToArray();
        foreach (var i in destroyOrder ?? Enumerable.Range(0, count))
            world.Destroy(all[i]);
        return world;
    }

    private static Entity[] Drain(World world, int count) =>
        Enumerable.Range(0, count).Select(_ => world.CreateEmpty()).ToArray();

    private static void ReplayInto(World replica, FrameDelta delta) => new CommandStream(replica).Replay(delta);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Large_batch_cancel_order_leaves_canonical_free_order(int mode)
    {
        const int free = 300, created = 200;
        using var source = WorldWithFreeSlots(free);
        using var replica = source.Clone();
        var untouched = Enumerable.Range(0, free - created).Reverse().Select(id => new Entity(id, 2));
        var stream = new CommandStream(source);
        var batch = new Entity[created];
        for (var i = 0; i < created; i++)
        {
            batch[i] = stream.Create();
            stream.Add(batch[i], new Value(i));
        }

        var cancelIndexes = Enumerable.Range(0, created).Where(i => i % 7 != 0).ToArray();
        if (mode == 1) Array.Reverse(cancelIndexes);
        if (mode == 2) new Random(12345).Shuffle(cancelIndexes);
        Assert.True(cancelIndexes.Length > 128);
        foreach (var i in cancelIndexes) stream.Destroy(batch[i]);

        var delta = stream.Snapshot();
        Assert.True(stream.Submit());
        ReplayInto(replica, delta);

        Assert.Equal(source.CanonicalChecksum(), replica.CanonicalChecksum());
        // Cancelled slots return in batch order with the next version; untouched slots stay below them.
        var cancelled = batch.Where((_, i) => i % 7 != 0).Select(e => new Entity(e.Id, e.Version + 1)).Reverse();
        var expected = cancelled.Concat(untouched).ToArray();
        Assert.Equal(expected, Drain(source, expected.Length));
        Assert.Equal(expected, Drain(replica, expected.Length));
        for (var i = 0; i < created; i += 7)
        {
            Assert.True(source.TryGet(batch[i], out Value s));
            Assert.True(replica.TryGet(batch[i], out Value r));
            Assert.Equal(new Value(i), s);
            Assert.Equal(s, r);
        }
    }

    [Fact]
    public void Interleaved_cancel_and_same_frame_reuse_keeps_replica_handles_identical()
    {
        using var source = WorldWithFreeSlots(200);
        using var replica = source.Clone();
        var stream = new CommandStream(source);
        var kept = new List<(Entity Entity, int Value)>();
        for (var i = 0; i < 150; i++)
        {
            var x = stream.Create();
            var y = stream.Create();
            stream.Destroy(x);
            var z = stream.Create();
            Assert.Equal(new Entity(x.Id, x.Version + 1), z);
            stream.Add(z, new Value(i));
            kept.Add((z, i));
            if (i % 3 == 0) stream.Destroy(y);
        }

        var delta = stream.Snapshot();
        Assert.True(stream.Submit());
        ReplayInto(replica, delta);

        foreach (var (entity, value) in kept)
        {
            Assert.True(source.TryGet(entity, out Value s));
            Assert.True(replica.TryGet(entity, out Value r));
            Assert.Equal(new Value(value), s);
            Assert.Equal(s, r);
        }
        Assert.Equal(source.CanonicalChecksum(), replica.CanonicalChecksum());
        Assert.Equal(Drain(source, 600), Drain(replica, 600));
    }

    [Fact]
    public void Mixed_replay_pops_through_real_id_removals_then_pushes_into_the_same_range()
    {
        using var world = WorldWithFreeSlots(5);
        var delta = new FrameDelta();
        Entity[] reserved = [new(1, 2), new(3, 2), new(-1, 0), new(-1, 1), new(-1, 2)];
        foreach (var e in reserved) delta.AddReserve(e);
        foreach (var e in reserved) delta.AddRelease(e);
        delta.Validate();
        ReplayInto(world, delta);
        Assert.Equal(0, world.EntityCount);
        Assert.Equal(new Entity[] { new(0, 3), new(2, 3), new(4, 3), new(3, 3), new(1, 3) }, Drain(world, 5));
    }

    [Fact]
    public void Repeated_non_top_removals_survive_compaction_and_restore()
    {
        using var world = WorldWithFreeSlots(4);
        var delta = new FrameDelta();
        for (var i = 0; i < 512; i++)
        {
            var entity = new Entity(i % 2, i / 2 + 2);
            delta.AddReserve(entity);
            delta.AddRelease(entity);
        }
        delta.Validate();
        ReplayInto(world, delta);
        var snapshot = world.CaptureState();
        Drain(world, 4);
        world.RestoreState(snapshot);
        var next = new FrameDelta();
        next.AddReserve(new Entity(0, 258));
        next.AddRelease(new Entity(0, 258));
        ReplayInto(world, next);
        Assert.Equal(new Entity[] { new(0, 259), new(1, 258), new(3, 2), new(2, 2) }, Drain(world, 4));
    }

    [Fact]
    public void Replay_failure_after_non_top_reservation_keeps_applied_prefix_and_survivor_order()
    {
        // Same slots, different free order: source frees e1,e2,e0; replica keeps e2 alive and frees e0,e1,e4.
        using var source = WorldWithFreeSlots(6, [1, 2, 0]);
        using var replica = WorldWithFreeSlots(6, [0, 1, 4]);
        var stream = new CommandStream(source);
        var first = stream.Create();
        stream.Add(first, new Value(11));
        var second = stream.Create();
        stream.Add(second, new Value(22));
        var delta = stream.Snapshot();
        Assert.Equal(0, first.Id);
        Assert.Equal(2, second.Id);
        stream.Clear();

        Assert.Throws<InvalidOperationException>(() => ReplayInto(replica, delta));

        Assert.True(replica.TryGet(first, out Value applied));
        Assert.Equal(new Value(11), applied);
        Assert.False(replica.IsAlive(second));
        Assert.Equal(
            new[] { new Entity(4, 2), new Entity(1, 2), new Entity(6, 1) },
            Drain(replica, 3));
    }
}
