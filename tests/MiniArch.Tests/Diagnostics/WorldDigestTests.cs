using System.Runtime.InteropServices;
using MiniArch.Diagnostics;

namespace MiniArchTests.Diagnostics;

file readonly record struct Position(int X, int Y);
file readonly record struct Velocity(int X, int Y, int Z);

[StructLayout(LayoutKind.Sequential)]
file struct DigestPadded
{
    public byte Tag;
    public int Value;
}

[StructLayout(LayoutKind.Sequential)]
file struct DigestFlag
{
    public bool Enabled;
    public byte Marker;
}

public class WorldDigestTests
{
    [Fact]
    public void BUG_WorldDigest_ignores_a_padding_only_difference_like_the_checksums()
    {
        using var worldA = new World();
        using var worldB = new World();
        var entityA = worldA.Create(new DigestPadded { Tag = 7, Value = 123456 }, new Position(1, 2));
        var entityB = worldB.Create(new DigestPadded { Tag = 7, Value = 123456 }, new Position(1, 2));
        var valueOffset = Marshal.OffsetOf<DigestPadded>(nameof(DigestPadded.Value)).ToInt32();
        DiagnosticsRawBytes.Fill<DigestPadded>(worldA, entityA, sizeof(byte), valueOffset, 0xA5);
        DiagnosticsRawBytes.Fill<DigestPadded>(worldB, entityB, sizeof(byte), valueOffset, 0x5A);
        Assert.Equal(worldA.Checksum(), worldB.Checksum());

        AssertSameDigest(WorldDigest.Compute(worldA), WorldDigest.Compute(worldB));
    }

    [Fact]
    public void BUG_WorldDigest_treats_any_nonzero_bool_as_true_like_the_checksums()
    {
        using var worldA = new World();
        using var worldB = new World();
        worldA.Create(new DigestFlag { Enabled = true, Marker = 3 });
        var entityB = worldB.Create(new DigestFlag { Enabled = true, Marker = 3 });
        DiagnosticsRawBytes.Set<DigestFlag>(worldB, entityB, 0, 0xFF);
        Assert.Equal(worldA.Checksum(), worldB.Checksum());

        AssertSameDigest(WorldDigest.Compute(worldA), WorldDigest.Compute(worldB));
    }

    private static void AssertSameDigest(WorldDigestResult expected, WorldDigestResult actual)
    {
        Assert.Equal(expected.PerComponent.Keys, actual.PerComponent.Keys);
        foreach (var (type, hash) in expected.PerComponent)
            Assert.True(hash.AsSpan().SequenceEqual(actual.PerComponent[type]), $"PerComponent[{type.Name}] differs.");
        Assert.Equal(expected.PerArchetype.Keys, actual.PerArchetype.Keys);
        foreach (var (key, hash) in expected.PerArchetype)
            Assert.True(hash.AsSpan().SequenceEqual(actual.PerArchetype[key]), $"PerArchetype[{key}] differs.");
        Assert.Equal(expected.Total, actual.Total);
    }

    [Fact]
    public void EmptyWorld_DigestIsStable()
    {
        using var world = new World();
        var d1 = WorldDigest.Compute(world);
        var d2 = WorldDigest.Compute(world);
        Assert.Equal(d1.Total, d2.Total);
        Assert.Equal(d1.Occupancy, d2.Occupancy);
        Assert.Equal(d1.FreeList, d2.FreeList);
    }

    [Fact]
    public void BUG_hash_properties_do_not_expose_mutable_result_storage()
    {
        using var world = new World();
        world.Create(new Position(1, 2));
        var digest = WorldDigest.Compute(world);

        var expectedTotal = digest.Total.ToArray();
        var expectedOccupancy = digest.Occupancy.ToArray();
        var expectedFreeList = digest.FreeList.ToArray();

        digest.Total[0] ^= 0xFF;
        digest.Occupancy[0] ^= 0xFF;
        digest.FreeList[0] ^= 0xFF;

        Assert.Equal(expectedTotal, digest.Total);
        Assert.Equal(expectedOccupancy, digest.Occupancy);
        Assert.Equal(expectedFreeList, digest.FreeList);
    }

    [Fact]
    public void BUG_hash_dictionaries_do_not_expose_mutable_result_storage()
    {
        using var world = new World();
        world.Create(new Position(1, 2));
        var digest = WorldDigest.Compute(world);
        var archetypeKey = Assert.Single(digest.PerArchetype.Keys);

        var expectedComponent = digest.PerComponent[typeof(Position)].ToArray();
        var expectedArchetype = digest.PerArchetype[archetypeKey].ToArray();

        digest.PerComponent[typeof(Position)][0] ^= 0xFF;
        digest.PerArchetype[archetypeKey][0] ^= 0xFF;

        Assert.Equal(expectedComponent, digest.PerComponent[typeof(Position)]);
        Assert.Equal(expectedArchetype, digest.PerArchetype[archetypeKey]);
    }

    [Fact]
    public void SameWorlds_SameDigest()
    {
        using var w1 = new World();
        using var w2 = new World();
        w1.Create(new Position(1, 2), new Velocity(4, 5, 6));
        w2.Create(new Position(1, 2), new Velocity(4, 5, 6));
        var d1 = WorldDigest.Compute(w1);
        var d2 = WorldDigest.Compute(w2);
        Assert.Equal(d1.Total, d2.Total);
    }

    [Fact]
    public void SameOccupancy_SameOccupancyHash()
    {
        using var w1 = new World();
        using var w2 = new World();
        w1.Create(new Position(1, 2));
        w2.Create(new Position(4, 5)); // different value, same occupancy
        var d1 = WorldDigest.Compute(w1);
        var d2 = WorldDigest.Compute(w2);
        Assert.Equal(d1.Occupancy, d2.Occupancy);
        Assert.NotEqual(d1.PerComponent[typeof(Position)], d2.PerComponent[typeof(Position)]);
        Assert.NotEqual(d1.Total, d2.Total);
    }

    [Fact]
    public void ComponentValueChange_OnlyThatComponentHashChanges()
    {
        using var w1 = new World();
        using var w2 = new World();
        w1.Create(new Position(1, 2), new Velocity(10, 20, 30));
        w2.Create(new Position(1, 2), new Velocity(99, 99, 99));

        var d1 = WorldDigest.Compute(w1);
        var d2 = WorldDigest.Compute(w2);

        Assert.Equal(d1.PerComponent[typeof(Position)], d2.PerComponent[typeof(Position)]);
        Assert.NotEqual(d1.PerComponent[typeof(Velocity)], d2.PerComponent[typeof(Velocity)]);
    }

    [Fact]
    public void DestroyEntity_FreeListHashChanges()
    {
        using var world = new World();
        var e = world.Create(new Position(1, 2));
        var d1 = WorldDigest.Compute(world);

        world.Destroy(e);
        var d2 = WorldDigest.Compute(world);

        Assert.NotEqual(d1.FreeList, d2.FreeList);
        Assert.NotEqual(d1.Occupancy, d2.Occupancy);
    }

    [Fact]
    public void DifferentEntityCount_DifferentOccupancy()
    {
        using var w1 = new World();
        using var w2 = new World();
        w1.Create(new Position(1, 2));
        w1.Create(new Position(4, 5));
        w2.Create(new Position(1, 2));
        var d1 = WorldDigest.Compute(w1);
        var d2 = WorldDigest.Compute(w2);
        Assert.NotEqual(d1.Occupancy, d2.Occupancy);
    }

    [Fact]
    public void EmptyWorld_HasEmptyPerComponent()
    {
        using var world = new World();
        var digest = WorldDigest.Compute(world);
        Assert.Empty(digest.PerComponent);
    }

    [Fact]
    public void MultipleComponents_AllHaveHashes()
    {
        using var world = new World();
        world.Create(new Position(1, 2), new Velocity(4, 5, 6));
        world.Create(new Position(7, 8));
        var digest = WorldDigest.Compute(world);
        Assert.Contains(typeof(Position), digest.PerComponent.Keys);
        Assert.Contains(typeof(Velocity), digest.PerComponent.Keys);
    }

    [Fact]
    public void Empty_archetype_does_not_shift_breakdown_keys_or_total()
    {
        using var withEmpty = new World();
        using var withoutEmpty = new World();
        withEmpty.Create(new Velocity(1, 2, 3));
        withoutEmpty.Create(new Velocity(1, 2, 3));

        // The empty signature sorts before every non-empty signature.
        var emptySignature = withEmpty.CreateEmpty();
        var existingSignature = withoutEmpty.Create(new Velocity(4, 5, 6));
        withEmpty.Destroy(emptySignature);
        withoutEmpty.Destroy(existingSignature);

        Assert.Equal(2, withEmpty.Archetypes.Length);
        Assert.Single(withoutEmpty.Archetypes);
        var first = WorldDigest.Compute(withEmpty);
        var second = WorldDigest.Compute(withoutEmpty);
        Assert.Equal(first.Total, second.Total);
        Assert.Equal(first.PerArchetype.Keys, second.PerArchetype.Keys);
        Assert.Equal(first.PerArchetype[0], second.PerArchetype[0]);
        Assert.Equal(first.PerComponent[typeof(Velocity)], second.PerComponent[typeof(Velocity)]);
    }

    [Fact]
    public void ArchetypeHashes_NotEmpty()
    {
        using var world = new World();
        world.Create(new Position(1, 2));
        world.Create(new Velocity(4, 5, 6));
        var digest = WorldDigest.Compute(world);
        Assert.NotEmpty(digest.PerArchetype);
    }
}
