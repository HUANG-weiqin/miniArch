using MiniArch.Core;

namespace MiniArchTests.Core;

// Flat archetype storage never grows past one segment: the constructor clamps
// its initial capacity, and a growth target above one segment promotes to
// chunked storage instead of allocating an oversized flat block.
public sealed class ArchetypeCapacityTests
{
    private readonly record struct Position(int X, int Y);

    // 64 bytes per row -> 32768 rows per segment. Plain fields so the v5
    // snapshot codec can store it.
    private readonly record struct Wide64(long A, long B, long C, long D, long E, long F, long G, long H);

    // 2048 bytes per row -> 1024 rows per segment.
    private unsafe struct Component2048
    {
        public int Value;
        public fixed byte Pad[2044];
    }

    // BUG: the archetype constructor allocated initialArchetypeCapacity rows of flat
    // storage without clamping to one segment. With 1 << 20 rows a
    // 2048-byte component overflowed the checked column-size product on the
    // first Create, although chunked storage holds it in 1024-row segments.
    [Fact]
    public void BUG_max_initial_archetype_capacity_world_creates_entity_with_2048_byte_component()
    {
        using var world = new World(initialArchetypeCapacity: 1 << 20);

        var entity = world.Create(new Component2048 { Value = 7 });

        Assert.Equal(7, world.Get<Component2048>(entity).Value);
    }

    // BUG: the same unclamped constructor capacity made one 8-byte entity cost
    // initialArchetypeCapacity rows (16 MB at 1 << 20) instead of at most one segment.
    [Fact]
    public void BUG_first_create_with_max_initial_archetype_capacity_allocates_at_most_one_segment()
    {
        using (var warm = new World(initialArchetypeCapacity: 1 << 20))
            warm.Create(new Position(1, 2));

        using var world = new World(initialArchetypeCapacity: 1 << 20);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var entity = world.Create(new Position(1, 2));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(world.TryGetLocation(entity, out var record));
        var archetype = record.Archetype!;
        Assert.True(archetype.Capacity <= archetype.SegmentCapacity,
            $"flat capacity {archetype.Capacity} exceeds one segment ({archetype.SegmentCapacity} rows)");
        // One segment of rows: an 8-byte Entity plus the 8-byte Position.
        var oneSegmentBytes = (long)archetype.SegmentCapacity * (8 + 8);
        Assert.True(allocated <= oneSegmentBytes + 64 * 1024,
            $"first Create allocated {allocated} B; one segment is {oneSegmentBytes} B");
    }

    // BUG: after promotion EnsureCapacity grew by (required - count) instead of
    // (required - capacity), so 600000 Position rows took 4 segments where 3
    // hold them; the extra one stayed as a permanently empty chunk.
    [Fact]
    public void BUG_promotion_allocates_only_the_segments_it_needs()
    {
        var registry = new ComponentRegistry();
        var position = registry.GetOrCreate<Position>();
        var archetype = new Archetype(new Signature(position), [typeof(Position)], capacity: 200_000);

        archetype.EnsureCapacity(600_000);

        Assert.True(archetype.IsChunked);
        Assert.Equal(262_144, archetype.SegmentCapacity);
        Assert.Equal(3, archetype.ChunkCount);
    }

    // BUG: Clone and Load allocate an archetype's rows with one AllocateRows
    // call. Above one segment that grew a single oversized flat block, so the
    // copy's chunk layout differed from the row-by-row source (visible through
    // GetChunks and parallel partitioning) and its next growth copied every row.
    [Theory]
    [InlineData("clone")]
    [InlineData("load")]
    public void BUG_clone_and_load_keep_the_source_chunk_layout(string path)
    {
        const int count = 40_000; // segment capacity for 64-byte rows is 32768
        using var source = new World();
        for (var i = 0; i < count; i++)
            source.Create(new Wide64(i, 0, 0, 0, 0, 0, 0, 0));

        using var copy = path == "clone" ? source.Clone() : SaveAndLoad(source);

        var query = new QueryDescription().With<Wide64>();
        Assert.Equal(new[] { 32_768, count - 32_768 }, ChunkCounts(source, query));
        Assert.Equal(ChunkCounts(source, query), ChunkCounts(copy, query));
    }

    private static World SaveAndLoad(World world)
    {
        using var stream = new MemoryStream();
        WorldSnapshot.Save(stream, world);
        stream.Position = 0;
        return WorldSnapshot.Load(stream);
    }

    private static int[] ChunkCounts(World world, QueryDescription query)
    {
        var chunks = world.Query(in query).GetChunks();
        var counts = new int[chunks.Length];
        for (var i = 0; i < chunks.Length; i++)
            counts[i] = chunks[i].Count;
        return counts;
    }
}
