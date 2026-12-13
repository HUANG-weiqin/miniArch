using System.Buffers;
using System.IO;
using System.IO.Hashing;
using System.Security.Cryptography;
using MiniArch.Core;

namespace MiniArchTests.Persistence;

/// <summary>
/// Save/Checksum merge small field writes into one call-scoped 16 KiB pooled
/// buffer. V5FormatSentinelTests pins the absolute bytes; these pin the buffer
/// boundaries, tail ordering, and isolation between failing/nested calls.
/// </summary>
public sealed class SnapshotWriteBufferingTests
{
    private const int BufferSize = 16 * 1024;

    private readonly record struct BufPosition(int X, int Y);
    private readonly record struct BufHealth(int Value);

    private static World BuildWorld(int count)
    {
        var world = new World();
        for (var i = 0; i < count; i++)
            world.Create(new BufPosition(i, i * 7), new BufHealth(i * 3));
        return world;
    }

    private static byte[] SaveBytes(World world)
    {
        var stream = new RecordingStream();
        WorldSnapshot.Save(stream, world);
        return stream.ToArray();
    }

    // Independent oracle: CRC32 and SHA-256 recomputed from the written bytes.
    private static void AssertSelfConsistent(World world, byte[] saved)
    {
        var payload = saved.AsSpan(0, saved.Length - sizeof(uint));
        Assert.Equal(Crc32.HashToUInt32(payload), BitConverter.ToUInt32(saved, payload.Length));
        Assert.Equal(SHA256.HashData(payload), world.CanonicalChecksum());
    }

    [Fact]
    public void Save_merges_writes_and_flushes_the_tail_before_the_trailer()
    {
        // Dirty pooled buffers must not leak into a small payload's tail.
        for (var i = 0; i < 4; i++)
        {
            var dirty = ArrayPool<byte>.Shared.Rent(BufferSize);
            dirty.AsSpan().Fill(0xA5);
            ArrayPool<byte>.Shared.Return(dirty);
        }

        using var small = BuildWorld(5);
        var tiny = new RecordingStream();
        WorldSnapshot.Save(tiny, small);
        Assert.Equal(2, tiny.WriteLengths.Count); // one tail flush + trailer
        AssertSelfConsistent(small, tiny.ToArray());

        using var large = BuildWorld(10_000);
        var stream = new RecordingStream();
        WorldSnapshot.Save(stream, large);
        var payload = stream.ToArray().Length - sizeof(uint);
        Assert.True(stream.WriteLengths.Count <= payload / (BufferSize / 2) + 2);
        Assert.All(stream.WriteLengths, length => Assert.True(length <= BufferSize));
        Assert.Equal(sizeof(uint), stream.WriteLengths[^1]);
        AssertSelfConsistent(large, stream.ToArray());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void Payload_around_exact_buffer_boundary_matches_the_independent_oracle(int extraRows)
    {
        // Empty signature: 7 header ints, signature length, row count and free count.
        // Each entity adds a slot version and an ID.
        using var world = new World();
        var count = (BufferSize - 10 * sizeof(int)) / (2 * sizeof(int)) + extraRows;
        for (var i = 0; i < count; i++) world.CreateEmpty();
        var saved = SaveBytes(world);
        Assert.Equal(BufferSize + extraRows * 8 + sizeof(uint), saved.Length);
        AssertSelfConsistent(world, saved);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(0)] // trailer write
    public void Save_stream_failure_propagates_and_does_not_poison_later_calls(int failingWrite)
    {
        using var world = BuildWorld(3_000);
        world.Destroy(new Entity(1, 1)); // force a pooled v5 row permutation
        var reference = SaveBytes(world);
        var canonical = world.CanonicalChecksum();
        var failOn = failingWrite == 0 ? new RecordingStream().CountWrites(world) : failingWrite;

        Assert.Throws<IOException>(() => WorldSnapshot.Save(new RecordingStream { FailOnWrite = failOn }, world));

        Assert.Equal(reference, SaveBytes(world));
        Assert.Equal(canonical, world.CanonicalChecksum());
    }

    [Fact]
    public void Save_stream_that_reenters_snapshot_apis_gets_isolated_buffers()
    {
        using var world = BuildWorld(3_000);
        world.Destroy(new Entity(1, 1)); // force a pooled v5 row permutation
        var reference = SaveBytes(world);
        var canonical = world.CanonicalChecksum();
        var legacy = world.Checksum();
        var nested = 0;

        using var other = BuildWorld(2_900);
        other.Destroy(new Entity(2, 1)); // same pool bucket, different order
        var nestedBytes = SaveBytes(other);
        var stream = new RecordingStream();
        stream.OnWrite = () =>
        {
            nested++;
            Assert.Equal(canonical, world.CanonicalChecksum());
            Assert.Equal(legacy, world.Checksum());
            Assert.Equal(nestedBytes, SaveBytes(other));
        };
        WorldSnapshot.Save(stream, world);

        Assert.True(nested > 1);
        Assert.Equal(reference, stream.ToArray());
    }

    private sealed class RecordingStream : MemoryStream
    {
        internal List<int> WriteLengths { get; } = [];
        internal int FailOnWrite { get; init; }
        internal Action? OnWrite { get; set; }

        internal int CountWrites(World world)
        {
            WorldSnapshot.Save(this, world);
            return WriteLengths.Count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            WriteLengths.Add(buffer.Length);
            if (WriteLengths.Count == FailOnWrite)
                throw new IOException("injected stream failure");
            OnWrite?.Invoke();
            base.Write(buffer);
        }
    }
}
