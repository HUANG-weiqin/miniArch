using System.Buffers.Binary;
using System.IO.Hashing;
using MiniArch;
using MiniArch.Core;

namespace MiniArchTests.Persistence;

public sealed class LockstepCheckpointTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Target(Entity Entity);

    [Fact]
    public void Joining_peer_preserves_recycle_order_after_query_destroy_and_deferred_replay()
    {
        using var source = new World();
        var first = source.Create(new Position(0, 0));
        for (var i = 1; i < 4; i++) source.Create(new Position(i, -i));
        source.Destroy(first); // Physical rows: 3, 1, 2. Canonical rows: 1, 2, 3.

        using var archive = new MemoryStream();
        WorldSnapshot.Save(archive, source);
        archive.Position = 0;
        using var canonical = WorldSnapshot.Load(archive);
        Assert.Equal(source.CanonicalChecksum(), canonical.CanonicalChecksum());
        Assert.NotEqual(source.Checksum(), canonical.Checksum());

        using var joined = Transfer(source);
        var query = new QueryDescription().With<Position>();
        source.Destroy(in query);
        joined.Destroy(in query);
        canonical.Destroy(in query);
        Assert.Equal(source.Checksum(), canonical.Checksum()); // This projection excludes the free list.
        Assert.NotEqual(source.CanonicalChecksum(), canonical.CanonicalChecksum());

        var sender = new CommandStream(source, deferredEntities: true);
        sender.Add(sender.Create(), new Position(9, -9));
        var delta = sender.Snapshot();
        sender.Clear();
        delta.Validate();
        sender.Replay(delta);
        new CommandStream(joined, deferredEntities: true).Replay(delta);
        new CommandStream(canonical, deferredEntities: true).Replay(delta);
        Assert.True(canonical.IsAlive(new Entity(3, 2)));
        Assert.True(source.IsAlive(new Entity(2, 2)));
        Assert.True(joined.IsAlive(new Entity(2, 2)));
        AssertSameState(source, joined);
    }

    [Fact]
    public void Chunked_rows_references_and_real_id_history_survive_join()
    {
        using var world = new World();
        var first = world.Create(new Position(0, 0));
        Assert.True(world.TryGetLocation(first, out var info));
        var capacity = info.Archetype!.SegmentCapacity;
        for (var i = 1; i < capacity + 4; i++) world.Create(new Position(i, -i));
        var follow = world.Create(new Target(new Entity(capacity + 3, 1)));
        world.Destroy(first);
        world.Destroy(new Entity(1, 1));
        using var checkpoint = new MemoryStream();
        WorldSnapshot.SaveCheckpoint(checkpoint, world);
        checkpoint.Position = 0;
        using var peer = WorldSnapshot.LoadCheckpoint(checkpoint);
        AssertSameState(world, peer);
        using var roundTrip = new MemoryStream();
        WorldSnapshot.SaveCheckpoint(roundTrip, peer);
        Assert.Equal(checkpoint.ToArray(), roundTrip.ToArray());
        Assert.Equal(new Position(capacity + 3, -capacity - 3), peer.Get<Position>(peer.Get<Target>(follow).Entity));

        var stream = new CommandStream(world);
        stream.Add(stream.Create(), new Position(-1, 1));
        var delta = stream.Snapshot();
        stream.Submit();
        new CommandStream(peer).Replay(delta);
        AssertSameState(world, peer);
    }

    [Fact]
    public void Checkpoint_and_v5_readers_reject_the_other_format()
    {
        using var world = new World();
        using var checkpoint = new MemoryStream();
        WorldSnapshot.SaveCheckpoint(checkpoint, world);
        checkpoint.Position = 0;
        Assert.Throws<InvalidDataException>(() => WorldSnapshot.Load(checkpoint));
        using var archive = new MemoryStream();
        WorldSnapshot.Save(archive, world);
        archive.Position = 0;
        Assert.Throws<InvalidDataException>(() => WorldSnapshot.LoadCheckpoint(archive));
        using var empty = Transfer(world);
        AssertSameState(world, empty);
    }

    [Fact]
    public void Checkpoint_rejects_pending_reservations_before_writing()
    {
        using var world = new World();
        var stream = new CommandStream(world);
        stream.Create();
        using var bytes = new MemoryStream();
        Assert.Throws<InvalidOperationException>(() => WorldSnapshot.SaveCheckpoint(bytes, world));
        Assert.Equal(0, bytes.Length);
        stream.Clear();
        using var peer = Transfer(world);
        AssertSameState(world, peer);
    }

    [Fact]
    public void Checkpoint_validates_crc_unique_ids_and_slot_coverage()
    {
        using var world = new World();
        world.CreateEmpty();
        world.CreateEmpty();
        using var bytes = new MemoryStream();
        WorldSnapshot.SaveCheckpoint(bytes, world);
        var data = bytes.ToArray();
        // Tail: two IDs, free count, CRC. Swap the IDs; the old CRC must fail.
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - 16), 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - 12), 0);
        Assert.Throws<InvalidDataException>(() => WorldSnapshot.LoadCheckpoint(new MemoryStream(data)));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - 12), 1);
        FixCrc(data);
        Assert.Throws<InvalidDataException>(() => WorldSnapshot.LoadCheckpoint(new MemoryStream(data)));

        // Drop the second ID and reduce the row count, leaving an unaccounted slot.
        Array.Resize(ref data, data.Length - sizeof(int));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - 16), 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - 8), 0);
        FixCrc(data);
        Assert.Throws<InvalidDataException>(() => WorldSnapshot.LoadCheckpoint(new MemoryStream(data)));

        static void FixCrc(Span<byte> bytes) =>
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[^4..], Crc32.HashToUInt32(bytes[..^4]));
    }

    private static World Transfer(World source)
    {
        using var bytes = new MemoryStream();
        WorldSnapshot.SaveCheckpoint(bytes, source);
        bytes.Position = 0;
        return WorldSnapshot.LoadCheckpoint(bytes);
    }

    private static void AssertSameState(World source, World joined)
    {
        Assert.Equal(source.Checksum(), joined.Checksum());
        Assert.Equal(source.CanonicalChecksum(), joined.CanonicalChecksum());
    }
}
