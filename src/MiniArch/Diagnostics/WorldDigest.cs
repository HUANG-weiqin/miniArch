using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MiniArch.Core;

namespace MiniArch.Diagnostics;

/// <summary>
/// Computes per-domain SHA-256 hashes for a <see cref="World"/>, enabling
/// rapid narrowing of lockstep divergence before running the heavier
/// <see cref="WorldDiff.Compare"/>.
/// </summary>
/// <remarks>
/// Component values are hashed in their <c>WorldSnapshot</c> field encoding
/// (CLR padding ignored, any non-zero bool as 1, little-endian), and component
/// types are identified and ordered by assembly-qualified name, so no domain
/// hash depends on component registration order. A component type that
/// <c>WorldSnapshot</c> cannot encode is hashed by its raw bytes.
/// <para/>
/// The per-archetype hashes, and therefore the total, follow physical row
/// order like <see cref="World.Checksum"/>. Use <see cref="World.CanonicalChecksum"/>
/// to compare exact v5 persistence state independently of row order; that hash
/// also observes initial archetype capacity, all slots and free-list order, but excludes
/// empty archetypes.
/// </remarks>
public static class WorldDigest
{
    /// <summary>
    /// Computes a structured digest of <paramref name="world"/> split by state domain.
    /// </summary>
    public static WorldDigestResult Compute(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        world.AssertNotDisposed();

        var occupancy = ComputeOccupancyHash(world);
        var freeList = ComputeFreeListHash(world);
        var perComponent = ComputePerComponentHashes(world);
        var perArchetype = ComputePerArchetypeHashes(world);

        using var total = CreateHash();
        AppendLengthPrefixed(total, occupancy);
        AppendLengthPrefixed(total, freeList);
        AppendLengthPrefixed(total, CombineComponentHashes(perComponent));
        AppendLengthPrefixed(total, CombineArchetypeHashes(perArchetype));
        return new WorldDigestResult(total.GetHashAndReset(), occupancy, freeList, perComponent, perArchetype);
    }

    private static byte[] ComputeOccupancyHash(World world)
    {
        var records = world.EntityRecords;
        var alive = 0;
        for (var id = 0; id < records.Length; id++)
        {
            if (records[id].IsOccupied)
                alive++;
        }

        using var hash = CreateHash();
        AppendInt32(hash, alive);
        for (var id = 0; id < records.Length; id++)
        {
            if (!records[id].IsOccupied)
                continue;
            AppendInt32(hash, id);
            AppendInt32(hash, records[id].Version);
        }
        return hash.GetHashAndReset();
    }

    private static byte[] ComputeFreeListHash(World world)
    {
        var freeList = world.FreeList;
        var records = world.EntityRecords;
        using var hash = CreateHash();
        AppendInt32(hash, freeList.Length);
        for (var index = 0; index < freeList.Length; index++)
        {
            var id = freeList[index];
            AppendInt32(hash, id);
            AppendInt32(hash, records[id].Version);
        }
        return hash.GetHashAndReset();
    }

    // One hash per component type: the entity count, then (id, value) in
    // entity-id order. The result is keyed in identity order.
    private static Dictionary<Type, byte[]> ComputePerComponentHashes(World world)
    {
        var counts = new Dictionary<Type, int>();
        foreach (var archetype in world.Archetypes)
        {
            if (archetype.EntityCount == 0)
                continue;
            foreach (var type in archetype.ComponentTypes)
                counts[type] = counts.GetValueOrDefault(type) + archetype.EntityCount;
        }

        var types = counts.Keys.ToArray();
        Array.Sort(types, CompareIdentity);
        var hashes = new Dictionary<Type, (IncrementalHash Hash, WorldSnapshot.ValueCodec Codec)>(types.Length);
        try
        {
            foreach (var type in types)
            {
                var hash = CreateHash();
                hashes.Add(type, (hash, WorldSnapshot.ValueCodec.For(type)));
                AppendInt32(hash, counts[type]);
            }

            var records = world.EntityRecords;
            for (var id = 0; id < records.Length; id++)
            {
                var record = records[id];
                if (!record.IsOccupied)
                    continue;

                var archetype = record.Archetype!;
                var componentTypes = archetype.ComponentTypes;
                for (var column = 0; column < componentTypes.Count; column++)
                {
                    var (hash, codec) = hashes[componentTypes[column]];
                    AppendInt32(hash, id);
                    codec.Append(hash, archetype.GetComponentBytes(column, record.RowIndex));
                }
            }

            var result = new Dictionary<Type, byte[]>(types.Length);
            foreach (var type in types)
                result.Add(type, hashes[type].Hash.GetHashAndReset());
            return result;
        }
        finally
        {
            foreach (var (hash, _) in hashes.Values)
                hash.Dispose();
        }
    }

    // One hash per non-empty archetype, keyed by its dense ordinal in identity
    // order: column identities, then entity ids and values in physical row order.
    private static Dictionary<int, byte[]> ComputePerArchetypeHashes(World world)
    {
        var result = new Dictionary<int, byte[]>();
        using var hash = CreateHash();
        foreach (var archetype in world.Archetypes)
        {
            var rows = archetype.EntityCount;
            if (rows == 0)
                continue;

            var componentTypes = archetype.ComponentTypes;
            var columns = new int[componentTypes.Count];
            for (var column = 0; column < columns.Length; column++)
                columns[column] = column;
            Array.Sort(columns, (left, right) => CompareIdentity(componentTypes[left], componentTypes[right]));

            AppendInt32(hash, columns.Length);
            foreach (var column in columns)
                AppendIdentity(hash, componentTypes[column]);

            AppendInt32(hash, rows);
            for (var row = 0; row < rows; row++)
                AppendInt32(hash, archetype.GetEntity(row).Id);

            foreach (var column in columns)
            {
                var codec = WorldSnapshot.ValueCodec.For(componentTypes[column]);
                for (var row = 0; row < rows; row++)
                    codec.Append(hash, archetype.GetComponentBytes(column, row));
            }

            result.Add(result.Count, hash.GetHashAndReset());
        }
        return result;
    }

    private static byte[] CombineComponentHashes(Dictionary<Type, byte[]> hashes)
    {
        using var hash = CreateHash();
        AppendInt32(hash, hashes.Count);
        foreach (var (type, value) in hashes)
        {
            AppendIdentity(hash, type);
            AppendLengthPrefixed(hash, value);
        }
        return hash.GetHashAndReset();
    }

    private static byte[] CombineArchetypeHashes(Dictionary<int, byte[]> hashes)
    {
        using var hash = CreateHash();
        AppendInt32(hash, hashes.Count);
        foreach (var (key, value) in hashes)
        {
            AppendInt32(hash, key);
            AppendLengthPrefixed(hash, value);
        }
        return hash.GetHashAndReset();
    }

    private static int CompareIdentity(Type left, Type right) =>
        StringComparer.Ordinal.Compare(ComponentSchemaCodec.GetSchemaName(left), ComponentSchemaCodec.GetSchemaName(right));

    private static IncrementalHash CreateHash() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    private static void AppendIdentity(IncrementalHash hash, Type type) =>
        AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(ComponentSchemaCodec.GetSchemaName(type)));

    // Length-prefixed, so concatenated fields cannot alias.
    private static void AppendLengthPrefixed(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        AppendInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }
}
