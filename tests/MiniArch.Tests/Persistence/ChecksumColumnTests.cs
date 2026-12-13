using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MiniArch.Core;

namespace MiniArchTests.Persistence;

/// <summary>
/// Independent oracles for column-wise checksum/snapshot writers. Expected hashes
/// are hand-built from the documented wire rules (field-name order, bool as 1/0,
/// no padding, tags without bytes), never from the writer under test or from
/// absolute assembly-qualified names.
/// </summary>
public sealed unsafe class ChecksumColumnTests
{
    // Contiguous, padding-free, name order == declaration order: eligible for raw copy.
    // 4096 B per row, so a 2 MiB segment holds fewer rows than the test creates.
    private struct Big { public long A; public fixed long B[511]; }
    private struct Seq { public long N; }
    // Traps: padding, bool, declaration order != field-name order, empty tag.
    private struct Padded { public byte Tag; public int Value; }
    private struct Flagged { public bool On; public byte V; }
    private struct Reordered { public int Zed; public int Alpha; }
    private struct Marker { }

    private delegate void ColumnWriter(BinaryWriter writer, Entity entity);

    private static Big MakeBig(int seed)
    {
        var value = default(Big);
        value.A = seed;
        for (var i = 0; i < 511; i++)
            value.B[i] = ((long)seed << 32) + i;
        return value;
    }

    // Big + Seq: 700 rows, then every third destroyed and 100 recreated. Ids come back
    // out of order, rows are swap-moved, the last chunk is partial and holds a dead tail.
    private static World BuildBig()
    {
        var world = new World(initialArchetypeCapacity: 8);
        var all = new List<Entity>();
        for (var i = 0; i < 700; i++)
            all.Add(world.Create(MakeBig(i), new Seq { N = i * 1_000_003L }));
        for (var i = 0; i < all.Count; i += 3)
            world.Destroy(all[i]);
        for (var i = 700; i < 800; i++)
            world.Create(MakeBig(i), new Seq { N = -i });
        return world;
    }

    private static World BuildTraps(byte paddingFill, byte trueRaw)
    {
        var world = new World(initialArchetypeCapacity: 4);
        var all = new List<Entity>();
        for (var i = 0; i < 12; i++)
        {
            var padded = new Padded { Tag = (byte)(i + 1), Value = -i * 77 };
            var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref padded, 1));
            bytes[1] = bytes[2] = bytes[3] = paddingFill;
            var flagged = new Flagged { On = false, V = (byte)(i * 5) };
            if (i % 3 != 0)
                Unsafe.As<bool, byte>(ref flagged.On) = trueRaw;
            all.Add(world.Create(padded, flagged, new Reordered { Zed = i, Alpha = 1000 - i }, new Marker()));
        }
        world.Destroy(all[1]);
        world.Destroy(all[6]);
        world.Destroy(all[4]);
        world.Create(new Padded { Tag = 99, Value = 7 }, new Flagged { On = true, V = 8 }, new Reordered { Zed = 9, Alpha = 10 }, new Marker());
        return world;
    }

    private static List<Entity> PhysicalOrder(World world)
    {
        var rows = new List<Entity>();
        foreach (var entity in world.Query(new QueryDescription()))
            rows.Add(entity);
        return rows;
    }

    // Documented Checksum() layout, single archetype: slot versions, columns in
    // ordinal identity order, entity ids in the given row order, then column values.
    private static byte[] Expected(World world, IReadOnlyList<Entity> rows, params (Type Type, ColumnWriter Write)[] columns)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(world.EntitySlotCount);
        writer.Write(1);
        foreach (var record in world.EntityRecords)
            writer.Write(record.Version);
        writer.Write(columns.Length);
        var ordered = columns.OrderBy(column => column.Type.AssemblyQualifiedName, StringComparer.Ordinal).ToArray();
        foreach (var column in ordered)
        {
            var identity = Encoding.UTF8.GetBytes(column.Type.AssemblyQualifiedName!);
            writer.Write(identity.Length);
            writer.Write(identity);
        }
        writer.Write(rows.Count);
        foreach (var row in rows)
            writer.Write(row.Id);
        foreach (var column in ordered)
            foreach (var row in rows)
                column.Write(writer, row);
        writer.Write(0);
        writer.Flush();
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    private static byte[] ExpectedBig(World world, IReadOnlyList<Entity> rows) => Expected(world, rows,
        (typeof(Big), (w, e) =>
        {
            var v = world.Get<Big>(e);
            w.Write(v.A);
            for (var i = 0; i < 511; i++) w.Write(v.B[i]);
        }),
        (typeof(Seq), (w, e) => w.Write(world.Get<Seq>(e).N)));

    private static byte[] ExpectedTraps(World world, IReadOnlyList<Entity> rows) => Expected(world, rows,
        (typeof(Padded), (w, e) => { var v = world.Get<Padded>(e); w.Write(v.Tag); w.Write(v.Value); }),
        (typeof(Flagged), (w, e) => { var v = world.Get<Flagged>(e); w.Write(Unsafe.As<bool, byte>(ref v.On) != 0 ? (byte)1 : (byte)0); w.Write(v.V); }),
        (typeof(Reordered), (w, e) => { var v = world.Get<Reordered>(e); w.Write(v.Alpha); w.Write(v.Zed); }), // name order
        (typeof(Marker), (_, _) => { }));

    private static byte[] Save(World world, bool checkpoint)
    {
        using var stream = new MemoryStream();
        if (checkpoint) WorldSnapshot.SaveCheckpoint(stream, world);
        else WorldSnapshot.Save(stream, world);
        return stream.ToArray();
    }

    [Fact]
    public void Checksum_of_a_multi_chunk_partial_churned_column_matches_the_hand_built_hash()
    {
        using var world = BuildBig();
        var rows = PhysicalOrder(world);
        Assert.Equal(700 - 234 + 100, rows.Count);
        Assert.False(rows.SequenceEqual(rows.OrderBy(e => e.Id))); // physical order is not id order
        var arch = Assert.Single(world.Archetypes, a => a.EntityCount == rows.Count);
        Assert.True(arch.ChunkCount > 1);
        Assert.InRange(arch.GetChunkRowCount(arch.ChunkCount - 1), 1, arch.GetChunkRowCount(0) - 1);
        Assert.Contains(world.EntityRecords.ToArray(), record => record.Version > 1);
        Assert.Equal(ExpectedBig(world, rows), world.Checksum());
    }

    [Fact]
    public void Checksum_of_padding_bool_reorder_and_tag_columns_matches_the_hand_built_hash()
    {
        using var world = BuildTraps(0xEE, 0x02);
        var rows = PhysicalOrder(world);
        Assert.False(rows.SequenceEqual(rows.OrderBy(e => e.Id)));
        Assert.Equal(ExpectedTraps(world, rows), world.Checksum());
    }

    [Fact]
    public void Padding_garbage_and_nonzero_bool_representations_change_no_output()
    {
        using var dirty = BuildTraps(0xEE, 0xFF);
        using var clean = BuildTraps(0x00, 0x01);
        Assert.Equal(clean.Checksum(), dirty.Checksum());
        Assert.Equal(clean.CanonicalChecksum(), dirty.CanonicalChecksum());
        Assert.Equal(Save(clean, checkpoint: false), Save(dirty, checkpoint: false));
        Assert.Equal(Save(clean, checkpoint: true), Save(dirty, checkpoint: true));
    }

    [Fact]
    public void Save_loads_back_every_value_in_id_order_and_physical_order_binds_the_checksum()
    {
        using var world = BuildBig();
        using var input = new MemoryStream(Save(world, checkpoint: false));
        using var loaded = WorldSnapshot.Load(input);
        var rows = PhysicalOrder(loaded);
        Assert.Equal(rows.OrderBy(e => e.Id), rows); // v5 rows are id-sorted
        Assert.Equal(world.CanonicalChecksum(), loaded.CanonicalChecksum());
        Assert.NotEqual(world.Checksum(), loaded.Checksum()); // same state, different physical order
        Assert.Equal(ExpectedBig(world, rows), loaded.Checksum());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Checkpoint_keeps_physical_order_and_values_for_chunked_and_trap_worlds(bool big)
    {
        using var world = big ? BuildBig() : BuildTraps(0xEE, 0x02);
        var bytes = Save(world, checkpoint: true);
        using var input = new MemoryStream(bytes);
        using var loaded = WorldSnapshot.LoadCheckpoint(input);
        var rows = PhysicalOrder(world);
        Assert.Equal(rows, PhysicalOrder(loaded));
        Assert.Equal(world.Checksum(), loaded.Checksum());
        Assert.Equal(world.CanonicalChecksum(), loaded.CanonicalChecksum());
        Assert.Equal(bytes, Save(loaded, checkpoint: true));
        Assert.Equal(big ? ExpectedBig(loaded, rows) : ExpectedTraps(loaded, rows), loaded.Checksum());
    }
}
