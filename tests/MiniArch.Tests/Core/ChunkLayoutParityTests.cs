using MiniArch.Core;

namespace MiniArchTests.Core;

// Non-empty chunk layout (the row counts of the ChunkViews that hold rows) is
// observable through GetChunks/ForEachChunk. For a given peak row count it must
// not depend on how the rows were allocated, so a lockstep replica that Replays
// a frame sees the same non-empty chunks as the host that Submitted it, and
// Clone/Load reproduce the source's non-empty chunks. Empty trailing views are
// history (segments are never released after a shrink) and are not compared;
// parallel partitioning skips them.
public sealed class ChunkLayoutParityTests
{
    // 8 KiB per row -> 256 rows per 2 MB segment.
    private unsafe struct Blob8K
    {
        public int Value;
        public fixed byte Pad[8188];
    }

    private const int InitialCapacity = 16;
    private const int FrameCreates = 300;

    // BUG: Replay pre-sized existing archetypes to the frame's create count, and
    // flat EnsureCapacity grew a single flat block past one segment. The host
    // that Submitted 300 creates (row by row) saw chunks [256, 45] while the
    // replica that Replayed the same delta saw one flat chunk [301].
    [Fact]
    public async Task BUG_replayed_frame_reproduces_submitted_chunk_layout()
    {
        using var host = new World(initialArchetypeCapacity: InitialCapacity);
        host.Create(new Blob8K { Value = -1 });
        var stream = new CommandStream(host);
        for (var i = 0; i < FrameCreates; i++)
        {
            var e = stream.Create();
            stream.Add(e, new Blob8K { Value = i });
        }
        var delta = await stream.SubmitAndSnapshotAsync();

        using var replica = new World(initialArchetypeCapacity: InitialCapacity);
        replica.Create(new Blob8K { Value = -1 });
        new CommandStream(replica).Replay(delta);

        Assert.Equal(host.CanonicalChecksum(), replica.CanonicalChecksum());
        Assert.Equal(Layout(host), Layout(replica));
    }

    [Fact]
    public void Direct_create_submit_clone_and_load_share_one_chunk_layout()
    {
        using var direct = new World(initialArchetypeCapacity: InitialCapacity);
        for (var i = 0; i <= FrameCreates; i++)
            direct.Create(new Blob8K { Value = i });
        var expected = Layout(direct);
        Assert.Equal(new[] { 256, 45 }, expected);

        using var submitted = new World(initialArchetypeCapacity: InitialCapacity);
        var stream = new CommandStream(submitted);
        for (var i = 0; i <= FrameCreates; i++)
        {
            var e = stream.Create();
            stream.Add(e, new Blob8K { Value = i });
        }
        stream.Submit();
        Assert.Equal(expected, Layout(submitted));

        using var clone = direct.Clone();
        Assert.Equal(expected, Layout(clone));

        using var buffer = new MemoryStream();
        WorldSnapshot.Save(buffer, direct);
        buffer.Position = 0;
        using var loaded = WorldSnapshot.Load(buffer);
        Assert.Equal(expected, Layout(loaded));
    }

    private static int[] Layout(World world)
    {
        var chunks = world.Query(new QueryDescription().With<Blob8K>()).GetChunks();
        var counts = new List<int>();
        foreach (var chunk in chunks)
        {
            if (chunk.Count > 0)
                counts.Add(chunk.Count);
        }
        return counts.ToArray();
    }
}
