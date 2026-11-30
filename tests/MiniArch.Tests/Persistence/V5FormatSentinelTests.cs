using System.IO;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MiniArch.Core;
using MiniArchTests.Persistence.V5Golden;

namespace MiniArchTests.Persistence;

/// <summary>
/// v5 format sentinel: pins the absolute v5 Save bytes, <see cref="World.CanonicalChecksum"/>
/// and <see cref="World.Checksum"/> of one fixed world.
/// </summary>
/// <remarks>
/// Every other persistence test is relational (A == B, before == after), so a
/// self-consistent change to the writer, the loader and the schema-shape
/// encoder would pass them all. This test is the only guard that the v5 bytes
/// and both checksums stay identical across refactors.
/// <para/>
/// The pinned values depend on:
/// <list type="bullet">
/// <item>the golden component types in <c>MiniArchTests.Persistence.V5Golden</c>
/// (namespace, names, field names and field types), and the test assembly
/// name and version, because schema identities are assembly-qualified names;</item>
/// <item>the System.Private.CoreLib version, because every struct field record in
/// a schema shape stores the field type's assembly-qualified name
/// (for example <c>System.Int32, System.Private.CoreLib, Version=8.0.0.0, ...</c>).
/// A target-framework bump is therefore a v5 byte change.</item>
/// </list>
/// Regeneration rule: change the fixture and the constants only for an
/// approved, intentional format change (same review bar as
/// <c>PublicApiBaseline.txt</c>). Set the environment variable
/// <c>MINIARCH_V5_SENTINEL_OUT</c> to a file path and run this test: it writes the
/// current Save bytes there and prints both checksums in the failure message.
/// Never re-capture to make a refactor pass.
/// </remarks>
public sealed class V5FormatSentinelTests
{
    private const string FixtureFileName = "V5FormatSentinel.snapshot";
    private const string OutputVariable = "MINIARCH_V5_SENTINEL_OUT";

    private const string ExpectedCanonicalChecksum = "369A17393065DE2C5152F38C11AF9631E8562875E800905BB42A5E70A8F3905E";
    private const string ExpectedChecksum = "A132605EE86194E5DA3518302476D3204284559A069B06153DFE3CC44A66A02B";

    // Allocator stack order (bottom to top) after BuildFixture.
    private static readonly int[] ExpectedFreeList = [14, 4, 0, 2];

    [Fact]
    public void V5_format_sentinel_pins_save_bytes_and_both_checksums()
    {
        using var world = BuildFixture(out _);
        var saved = Save(world);
        var canonical = Convert.ToHexString(world.CanonicalChecksum());
        var checksum = Convert.ToHexString(world.Checksum());

        var output = Environment.GetEnvironmentVariable(OutputVariable);
        if (!string.IsNullOrEmpty(output))
            File.WriteAllBytes(output, saved);

        var report = $"CanonicalChecksum={canonical} Checksum={checksum} SaveLength={saved.Length}";
        Assert.True(ExpectedCanonicalChecksum == canonical, $"v5 CanonicalChecksum changed. {report}");
        Assert.True(ExpectedChecksum == checksum, $"Checksum() changed. {report}");

        // CanonicalChecksum is SHA-256 over Save without its CRC32 trailer.
        Assert.Equal(canonical, Convert.ToHexString(SHA256.HashData(saved.AsSpan(0, saved.Length - sizeof(uint)))));
        Assert.Equal(
            Crc32.HashToUInt32(saved.AsSpan(0, saved.Length - sizeof(uint))),
            BitConverter.ToUInt32(saved, saved.Length - sizeof(uint)));

        Assert.True(ReadFixture().AsSpan().SequenceEqual(saved), $"v5 Save bytes differ from {FixtureFileName}. {report}");
    }

    [Fact]
    public void V5_format_sentinel_fixture_loads_to_the_fixture_world()
    {
        var fixture = ReadFixture();
        using var expected = BuildFixture(out var live);
        using var loaded = WorldSnapshot.Load(new MemoryStream(fixture, writable: false));

        Assert.Equal(ExpectedCanonicalChecksum, Convert.ToHexString(loaded.CanonicalChecksum()));
        Assert.Equal(fixture, Save(loaded));
        Assert.Equal(expected.EntityCount, loaded.EntityCount);
        Assert.Equal(ExpectedFreeList, loaded.FreeList.ToArray());
        Assert.Equal(expected.FreeList.ToArray(), loaded.FreeList.ToArray());
        Assert.Equal(3, loaded.EntityRecords[14].Version);
        Assert.True(loaded.IsAlive(new Entity(3, 2)), "The recycled {Padded, Mode} row keeps version 2.");

        foreach (var entity in live)
        {
            Assert.True(loaded.IsAlive(entity), $"{entity} must be alive after Load.");
            AssertSameComponents(expected, loaded, entity);
        }

        // The persisted free-list order decides the next allocations.
        for (var index = 0; index <= ExpectedFreeList.Length; index++)
            Assert.Equal(expected.CreateEmpty(), loaded.CreateEmpty());
    }

    /// <summary>
    /// Builds the fixed world. Every step is deterministic; change nothing here
    /// without an approved format change (see the class remarks).
    /// </summary>
    private static World BuildFixture(out List<Entity> live)
    {
        // initialArchetypeCapacity is persisted in the v5 header.
        var world = new World(initialArchetypeCapacity: 4);
        live = [];

        // Archetype {Scalars}: created first, so runtime component ids do not
        // follow identity order.
        for (var index = 0; index < 2; index++)
            live.Add(world.Create(Scalars(index)));

        // Archetype {Padded, Mode}: 7 rows, grown past the initial capacity of 4.
        var padded = new List<Entity>();
        for (var index = 0; index < 7; index++)
            padded.Add(world.Create(new GoldenPadded { Tag = (byte)(index + 1), Value = 1000 + index }, (GoldenMode)(index % 3 - 1)));

        // Archetype {Flags, Inline, Fixed}.
        for (var index = 0; index < 3; index++)
            live.Add(world.Create(Flags(index), Inline(index), Fixed(index)));

        // Archetype {Nested, Padded, Scalars}.
        for (var index = 0; index < 2; index++)
        {
            live.Add(world.Create(
                new GoldenNested { Inner = new GoldenPadded { Tag = (byte)(40 + index), Value = -40 - index }, Mode = GoldenMode.Halt },
                new GoldenPadded { Tag = (byte)(50 + index), Value = 5000 + index },
                Scalars(10 + index)));
        }

        // Swap-remove: the last {Padded, Mode} row moves into row 1, then the
        // recycled id 3 (version 2) is appended, so physical row order differs
        // from entity-id order.
        world.Destroy(padded[1]);
        padded.RemoveAt(1);
        padded.Add(world.Create(new GoldenPadded { Tag = 99, Value = 99_000 }, GoldenMode.Run));
        live.AddRange(padded);

        // A recycled slot reaches version 3 and stays free; an archetype that
        // ends empty is excluded from the canonical payload.
        var transient = world.Create(Flags(7));
        world.Destroy(transient);
        transient = world.Create(Flags(8));
        world.Destroy(transient);

        // Non-monotonic free-list order.
        foreach (var index in new[] { 4, 0, 2 })
        {
            var victim = live.Find(entity => entity.Id == index);
            world.Destroy(victim);
            live.Remove(victim);
        }

        // Values the codec must canonicalize: poisoned padding and bool 0xFF.
        foreach (var entity in live)
        {
            if (world.Has<GoldenPadded>(entity))
                PoisonPadding(world, entity, (byte)(0xA0 + entity.Id));
        }
        var flagged = live.Find(entity => world.Has<GoldenFlags>(entity));
        SetRawByte<GoldenFlags>(world, flagged, 0, 0xFF);

        return world;
    }

    private static GoldenScalars Scalars(int seed) => new()
    {
        S8 = (sbyte)(-seed - 1),
        U16 = (ushort)(0xF00D + seed),
        C = (char)('a' + seed),
        U32 = 0xDEAD_0000u + (uint)seed,
        U64 = 0x0123_4567_89AB_CDEFul + (ulong)seed,
        F = 1.5f + seed,
        D = -2.25 - seed,
        I64 = long.MinValue + seed,
    };

    private static GoldenFlags Flags(int seed) => new() { Enabled = seed % 2 == 0, Marker = (byte)(seed + 3) };

    private static GoldenInline Inline(int seed)
    {
        var values = new GoldenInts();
        values[0] = seed;
        values[1] = -seed - 100;
        values[2] = int.MaxValue - seed;
        return new GoldenInline { Values = values, Tail = (ushort)(seed * 7) };
    }

    private static unsafe GoldenFixed Fixed(int seed)
    {
        var value = new GoldenFixed { Count = seed + 1 };
        value.Values[0] = (short)(-seed);
        value.Values[1] = (short)(seed * 11);
        value.Values[2] = short.MaxValue;
        return value;
    }

    private static void AssertSameComponents(World expected, World loaded, Entity entity) =>
        Assert.Equal(Describe(expected, entity), Describe(loaded, entity));

    // Logical field values only: padding and the bool's CLR byte are not state.
    private static unsafe string Describe(World world, Entity entity)
    {
        var parts = new List<string>();
        if (world.Has<GoldenScalars>(entity))
        {
            var s = world.Get<GoldenScalars>(entity);
            parts.Add($"Scalars({s.S8},{s.U16},{(int)s.C},{s.U32},{s.U64},{BitConverter.SingleToInt32Bits(s.F)},{BitConverter.DoubleToInt64Bits(s.D)},{s.I64})");
        }
        if (world.Has<GoldenPadded>(entity))
        {
            var p = world.Get<GoldenPadded>(entity);
            parts.Add($"Padded({p.Tag},{p.Value})");
        }
        if (world.Has<GoldenMode>(entity))
            parts.Add($"Mode({(short)world.Get<GoldenMode>(entity)})");
        if (world.Has<GoldenFlags>(entity))
        {
            var f = world.Get<GoldenFlags>(entity);
            parts.Add($"Flags({GetRawBytes<GoldenFlags>(world, entity)[0] != 0},{f.Marker})");
        }
        if (world.Has<GoldenInline>(entity))
        {
            var i = world.Get<GoldenInline>(entity);
            parts.Add($"Inline({i.Values[0]},{i.Values[1]},{i.Values[2]},{i.Tail})");
        }
        if (world.Has<GoldenFixed>(entity))
        {
            var x = world.Get<GoldenFixed>(entity);
            parts.Add($"Fixed({x.Count},{x.Values[0]},{x.Values[1]},{x.Values[2]})");
        }
        if (world.Has<GoldenNested>(entity))
        {
            var n = world.Get<GoldenNested>(entity);
            parts.Add($"Nested({n.Inner.Tag},{n.Inner.Value},{(short)n.Mode})");
        }
        return string.Join(";", parts);
    }

    private static byte[] Save(World world)
    {
        using var stream = new MemoryStream();
        WorldSnapshot.Save(stream, world);
        return stream.ToArray();
    }

    private static byte[] ReadFixture() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Persistence", FixtureFileName));

    private static byte[] GetRawBytes<T>(World world, Entity entity) where T : unmanaged
    {
        Assert.True(world.TryGetLocation(entity, out var location));
        var column = location.Archetype!.GetComponentIndex(ComponentRegistry.Shared.GetOrCreate<T>());
        return location.Archetype.GetComponentBytes(column, location.RowIndex).ToArray();
    }

    private static void SetRawByte<T>(World world, Entity entity, int offset, byte value) where T : unmanaged
    {
        Assert.True(world.TryGetLocation(entity, out var location));
        var column = location.Archetype!.GetComponentIndex(ComponentRegistry.Shared.GetOrCreate<T>());
        var bytes = location.Archetype.GetComponentBytes(column, location.RowIndex);
        Assert.InRange(offset, 0, bytes.Length - 1);
        Unsafe.Add(ref MemoryMarshal.GetReference(bytes), offset) = value;
    }

    private static void PoisonPadding(World world, Entity entity, byte value)
    {
        var valueOffset = Marshal.OffsetOf<GoldenPadded>(nameof(GoldenPadded.Value)).ToInt32();
        Assert.True(valueOffset > sizeof(byte), "GoldenPadded must contain CLR padding.");
        for (var offset = sizeof(byte); offset < valueOffset; offset++)
            SetRawByte<GoldenPadded>(world, entity, offset, value);
    }
}
