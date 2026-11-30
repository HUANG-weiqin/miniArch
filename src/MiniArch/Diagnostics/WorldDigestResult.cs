using System.Collections.ObjectModel;

namespace MiniArch.Diagnostics;

/// <summary>
/// A breakdown of a <see cref="World"/> into per-domain SHA-256 hashes.
/// Use to rapidly narrow down which state domain diverged before running
/// the heavier <see cref="WorldDiff.Compare"/>.
/// </summary>
/// <remarks>
/// Values are hashed like the checksums encode them (CLR padding ignored), and
/// no hash depends on component registration order. The <see cref="Total"/>
/// hash includes <see cref="PerArchetype"/>, which follows physical row order,
/// so it is not equivalent to <see cref="World.CanonicalChecksum"/>; that hash
/// canonicalizes row order and covers the exact v5 persistence state.
/// </remarks>
public readonly struct WorldDigestResult
{
    private readonly byte[]? _total;
    private readonly byte[]? _occupancy;
    private readonly byte[]? _freeList;
    private readonly Dictionary<Type, byte[]>? _perComponent;
    private readonly Dictionary<int, byte[]>? _perArchetype;

    /// <summary>Gets a defensive copy of the combined hash of all domains.</summary>
    public byte[] Total => CopyHash(_total);

    /// <summary>Gets a defensive copy of the hash of alive entity IDs and versions (sorted by ID).</summary>
    public byte[] Occupancy => CopyHash(_occupancy);

    /// <summary>Gets a defensive copy of the hash of free-list entries (ID, version).</summary>
    public byte[] FreeList => CopyHash(_freeList);

    /// <summary>
    /// Gets a defensive snapshot of component-type hashes: entity count, then
    /// entity ids and field values in entity-id order.
    /// </summary>
    public IReadOnlyDictionary<Type, byte[]> PerComponent => CopyHashes(_perComponent);

    /// <summary>
    /// Gets a defensive snapshot of non-empty archetype hashes keyed by their
    /// dense ordinal in signature order: component identities, then entity ids
    /// and field values in physical row order.
    /// </summary>
    public IReadOnlyDictionary<int, byte[]> PerArchetype => CopyHashes(_perArchetype);

    internal WorldDigestResult(
        byte[] total,
        byte[] occupancy,
        byte[] freeList,
        Dictionary<Type, byte[]> perComponent,
        Dictionary<int, byte[]> perArchetype)
    {
        _total = total;
        _occupancy = occupancy;
        _freeList = freeList;
        _perComponent = perComponent;
        _perArchetype = perArchetype;
    }

    private static byte[] CopyHash(byte[]? hash)
        => hash is null ? null! : (byte[])hash.Clone();

    private static IReadOnlyDictionary<TKey, byte[]> CopyHashes<TKey>(Dictionary<TKey, byte[]>? hashes)
        where TKey : notnull
    {
        if (hashes is null)
            return null!;

        var copy = new Dictionary<TKey, byte[]>(hashes.Count, hashes.Comparer);
        foreach (var (key, hash) in hashes)
            copy.Add(key, (byte[])hash.Clone());
        return new ReadOnlyDictionary<TKey, byte[]>(copy);
    }
}
