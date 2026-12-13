using System.Runtime.InteropServices;
using MiniArch.Core;

namespace MiniArchTests.Core;

public sealed class WorldAccessTests
{
    private readonly record struct Key(int Id);
    private readonly record struct Buff(int Value);
    private readonly record struct Pair(long X, long Y);
    private readonly record struct Gap(int Value);
    private readonly record struct Later(int A, int B);
    [StructLayout(LayoutKind.Sequential, Size = 4096)]
    private struct Wide { public int Value; }

    [Fact]
    public void Flat_growth_promotion_and_restore_use_the_current_offsets()
    {
        using var world = new World(initialArchetypeCapacity: 1);
        var first = world.Create(new Key(12), new Wide { Value = 34 }, new Pair(56, 78));
        var query = world.Query(new QueryDescription().With<Wide>().With<Pair>());
        Assert.Equal(1, query.GetChunks().Length);
        using var before = world.CaptureState();
        for (var i = 1; i <= 700; i++)
        {
            var e = world.Create(new Key(i), new Wide { Value = i }, new Pair(-i, i));
            Assert.Equal(new Pair(-i, i), world.GetRef<Pair>(e));
            Assert.True(world.TryGet<Wide>(first, out var wide));
            Assert.Equal(34, wide.Value);
            world.Set(e, new Pair(i, -i));
            Assert.Equal(new Pair(i, -i), world.Access(e).Get<Pair>());
        }
        Assert.True(query.GetChunks().Length > 1);
        foreach (var chunk in query.GetChunks())
        {
            var ids = chunk.GetEntities();
            Assert.True(chunk.TryGetSpan<Pair>(out var pairs));
            for (var i = 0; i < ids.Length; i++)
                Assert.Equal(world.Get<Pair>(ids[i]), pairs[i]);
        }
        world.RestoreState(before);
        Assert.Equal(new Key(12), world.Get<Key>(first));
        Assert.Equal(new Pair(56, 78), query.GetChunks()[0].GetSpan<Pair>()[0]);
        Assert.Equal(34, world.GetRef<Wide>(first).Value);
        Assert.True(query.GetChunks()[1].GetSpan<Pair>().IsEmpty);
    }

    [Fact]
    public void Absent_component_does_not_alias_column_zero_or_a_previous_row()
    {
        using var world = new World();
        world.Create(new Gap(1));
        world.Create(new Later(2, 3)); // register after Gap so its map includes the hole
        var e = world.Create(new Later(4, 5));
        Assert.False(world.Has<Gap>(e));
        Assert.False(world.Access(e).Has<Gap>());
        Assert.False(world.TryGet<Gap>(e, out var missing));
        Assert.Equal(default, missing);
        Assert.Throws<InvalidOperationException>(() => world.Set(e, new Gap(99)));
        Assert.Throws<InvalidOperationException>(() => world.GetRef<Gap>(e));
        Assert.Equal(new Later(4, 5), world.Get<Later>(e));
    }

    [Fact]
    public void Segment_growth_refreshes_only_affected_views_once_under_parallel_reads()
    {
        using var world = new World();
        world.Create(new Key(1));
        world.Create(new Pair(2, 3));
        var keys = world.GetOrCreateQueryCache(new QueryDescription().With<Key>());
        var pairs = world.GetOrCreateQueryCache(new QueryDescription().With<Pair>());
        var a = keys.GetArchetypeSpan()[0];
        var b = pairs.GetArchetypeSpan()[0];
        a.ForceChunkedForTesting();
        a.AddSegmentForTesting();
        a.AddSegmentForTesting();
        Parallel.For(0, 64, _ =>
        {
            Assert.Equal(3, keys.GetChunkViewSpan().Length);
            Assert.Equal(1, pairs.GetChunkViewSpan().Length);
        });
        Assert.Equal(2, keys.RefreshCount);
        Assert.Equal(1, pairs.RefreshCount);
        b.ForceChunkedForTesting();
        b.AddSegmentForTesting();
        Assert.Equal(2, pairs.GetChunkViewSpan().Length);
        Assert.Equal(3, keys.GetChunkViewSpan().Length);
        Assert.Equal(2, keys.RefreshCount);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Whole_archetypes_and_reordered_suffix_match_scalar_replay(bool add, bool reorder)
    {
        using var world = new World();
        var stream = new CommandStream(world);
        var ids = new Entity[64];
        for (var group = 0; group < 2; group++)
        {
            Entity Create(int i) => group == 0 ? world.Create(new Key(i)) : world.Create(new Key(i), new Pair(i, -i));
            var warm = Create(-1);
            world.Add(warm, new Buff(17)); // warm the edge, including the reverse direction
            if (!add) world.Remove<Buff>(warm); // leave one existing destination row
            for (var i = group * 32; i < group * 32 + 32; i++)
            {
                ids[i] = Create(i);
                if (!add) world.Add(ids[i], new Buff(100 + i));
            }
        }
        if (reorder) (ids[^1], ids[^2]) = (ids[^2], ids[^1]);
        using var replica = world.Clone();
        for (var i = 0; i < ids.Length; i++)
            if (add) stream.Add(ids[i], new Buff(i));
            else stream.Remove<Buff>(ids[i]);
        var delta = stream.Snapshot();
        Assert.True(stream.Submit());
        new CommandStream(replica).Replay(delta);
        Assert.Equal(replica.Checksum(), world.Checksum());
        Assert.Equal(replica.CanonicalChecksum(), world.CanonicalChecksum());
        for (var i = 0; i < ids.Length; i++)
        {
            Assert.Equal(replica.Get<Key>(ids[i]), world.Get<Key>(ids[i]));
            Assert.Equal(add, world.Has<Buff>(ids[i]));
            if (add) Assert.Equal(new Buff(i), world.Get<Buff>(ids[i]));
        }
    }

    [Fact]
    public void Matching_ids_do_not_hide_a_reused_slot_or_change_partial_application()
    {
        using var world = new World();
        var warm = world.Create(new Key(0));
        world.Add(warm, new Buff(0));
        var first = world.Create(new Key(1));
        var last = world.Create(new Key(2));
        var stream = new CommandStream(world);
        stream.Add(first, new Buff(1));
        stream.Add(last, new Buff(2));
        world.Destroy(last);
        var reused = world.Create(new Key(3));
        Assert.Equal(last.Id, reused.Id);
        stream.Submit();
        Assert.False(world.Has<Buff>(reused));
        world.Remove<Buff>(first);
        stream.Add(reused, new Buff(3));
        stream.Add(first, new Buff(4));
        stream.Add(first, new Buff(5));
        Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Equal(new Buff(3), world.Get<Buff>(reused));
        Assert.Equal(new Buff(4), world.Get<Buff>(first));
    }
}
