using System.Runtime.CompilerServices;

namespace MiniArch.Core;

/// <summary>
/// 512-bit bitmask backed by eight ulong fields.
/// Enables fast archetype matching for component ids 0..511.
/// </summary>
internal readonly struct ComponentMask : IEquatable<ComponentMask>
{
    /// <summary>Bits 0..63.</summary>
    public readonly ulong B0;
    /// <summary>Bits 64..127.</summary>
    public readonly ulong B1;
    /// <summary>Bits 128..191.</summary>
    public readonly ulong B2;
    /// <summary>Bits 192..255.</summary>
    public readonly ulong B3;
    /// <summary>Bits 256..319.</summary>
    public readonly ulong B4;
    /// <summary>Bits 320..383.</summary>
    public readonly ulong B5;
    /// <summary>Bits 384..447.</summary>
    public readonly ulong B6;
    /// <summary>Bits 448..511.</summary>
    public readonly ulong B7;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ComponentMask(ulong b0, ulong b1, ulong b2, ulong b3,
                         ulong b4 = 0, ulong b5 = 0, ulong b6 = 0, ulong b7 = 0)
    {
        B0 = b0; B1 = b1; B2 = b2; B3 = b3;
        B4 = b4; B5 = b5; B6 = b6; B7 = b7;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsZero() =>
        B0 == 0 && B1 == 0 && B2 == 0 && B3 == 0 &&
        B4 == 0 && B5 == 0 && B6 == 0 && B7 == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(ComponentMask other) =>
        B0 == other.B0 && B1 == other.B1 && B2 == other.B2 && B3 == other.B3 &&
        B4 == other.B4 && B5 == other.B5 && B6 == other.B6 && B7 == other.B7;

    public override bool Equals(object? obj) => obj is ComponentMask other && Equals(other);

    /// <summary>
    /// FNV-1a hash over all eight lanes.
    /// Deterministic across runtimes and .NET versions. Used both for
    /// dictionary lookups and for the mask-cache replacement slot index
    /// in <see cref="MiniArch.Core.CommandStream.ResolveArchetype"/>.
    /// </summary>
    public override int GetHashCode()
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            h = (h ^ B0) * 1099511628211UL;
            h = (h ^ B1) * 1099511628211UL;
            h = (h ^ B2) * 1099511628211UL;
            h = (h ^ B3) * 1099511628211UL;
            h = (h ^ B4) * 1099511628211UL;
            h = (h ^ B5) * 1099511628211UL;
            h = (h ^ B6) * 1099511628211UL;
            h = (h ^ B7) * 1099511628211UL;
            return (int)(h ^ (h >> 32));
        }
    }

    /// <summary>
    /// Returns true when every bit set in <paramref name="other"/> is also set
    /// in this mask. Used for "required" archetype filtering.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsSupersetOf(in ComponentMask other) =>
        (B0 & other.B0) == other.B0 &&
        (B1 & other.B1) == other.B1 &&
        (B2 & other.B2) == other.B2 &&
        (B3 & other.B3) == other.B3 &&
        (B4 & other.B4) == other.B4 &&
        (B5 & other.B5) == other.B5 &&
        (B6 & other.B6) == other.B6 &&
        (B7 & other.B7) == other.B7;

    /// <summary>
    /// Returns true when this mask and <paramref name="other"/> share at least
    /// one set bit. Used for "excluded" and "any" archetype filtering.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Intersects(in ComponentMask other) =>
        (B0 & other.B0) != 0 ||
        (B1 & other.B1) != 0 ||
        (B2 & other.B2) != 0 ||
        (B3 & other.B3) != 0 ||
        (B4 & other.B4) != 0 ||
        (B5 & other.B5) != 0 ||
        (B6 & other.B6) != 0 ||
        (B7 & other.B7) != 0;

    /// <summary>
    /// Tests whether bit <paramref name="id"/> is set.
    /// Returns <c>false</c> for ids outside 0..511 — the caller must fall back
    /// to a linear/binary search for those.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasBit(int id)
    {
        var cid = (uint)id;
        if (cid < 64)       return (B0 & (1UL << (int)cid)) != 0;
        else if (cid < 128) return (B1 & (1UL << (int)(cid - 64))) != 0;
        else if (cid < 192) return (B2 & (1UL << (int)(cid - 128))) != 0;
        else if (cid < 256) return (B3 & (1UL << (int)(cid - 192))) != 0;
        else if (cid < 320) return (B4 & (1UL << (int)(cid - 256))) != 0;
        else if (cid < 384) return (B5 & (1UL << (int)(cid - 320))) != 0;
        else if (cid < 448) return (B6 & (1UL << (int)(cid - 384))) != 0;
        else if (cid < 512) return (B7 & (1UL << (int)(cid - 448))) != 0;
        else return false;
    }
}

/// <summary>
/// Mutable 512-bit set over component ids: builds a <see cref="ComponentMask"/>
/// incrementally (<see cref="SetBit"/>) and doubles as the per-chain "seen"
/// set for last-wins deduplication (<see cref="TrySet"/>). Both are marked
/// <see cref="MethodImplOptions.AggressiveInlining"/> so a local builder costs
/// the same as a hand-written if/else chain at the call site.
/// </summary>
/// <remarks>
/// Ids &gt;= 512 have no bit: <see cref="SetBit"/> drops them and
/// <see cref="TrySet"/> returns false. A mask built from such ids is not
/// canonical; callers check <see cref="World.IsMaskCanonical"/> or handle
/// those ids separately.
/// </remarks>
internal struct MaskBuilder
{
    public ulong B0, B1, B2, B3, B4, B5, B6, B7;

    /// <summary>
    /// Sets the bit for the given component id. No-op for ids &gt;= 512.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBit(int id)
    {
        var cid = (uint)id;
        if (cid < 64)        B0 |= 1UL << (int)cid;
        else if (cid < 128)  B1 |= 1UL << (int)(cid - 64);
        else if (cid < 192)  B2 |= 1UL << (int)(cid - 128);
        else if (cid < 256)  B3 |= 1UL << (int)(cid - 192);
        else if (cid < 320)  B4 |= 1UL << (int)(cid - 256);
        else if (cid < 384)  B5 |= 1UL << (int)(cid - 320);
        else if (cid < 448)  B6 |= 1UL << (int)(cid - 384);
        else if (cid < 512)  B7 |= 1UL << (int)(cid - 448);
    }

    /// <summary>
    /// Sets the bit for <paramref name="id"/> and returns true when it was not
    /// set before. Returns false, without touching any lane, when the bit was
    /// already set or <paramref name="id"/> is outside 0..511.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySet(int id)
    {
        var cid = (uint)id;
        if (cid < 64)        return TrySetInLane(ref B0, (int)cid);
        else if (cid < 128)  return TrySetInLane(ref B1, (int)(cid - 64));
        else if (cid < 192)  return TrySetInLane(ref B2, (int)(cid - 128));
        else if (cid < 256)  return TrySetInLane(ref B3, (int)(cid - 192));
        else if (cid < 320)  return TrySetInLane(ref B4, (int)(cid - 256));
        else if (cid < 384)  return TrySetInLane(ref B5, (int)(cid - 320));
        else if (cid < 448)  return TrySetInLane(ref B6, (int)(cid - 384));
        else if (cid < 512)  return TrySetInLane(ref B7, (int)(cid - 448));
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TrySetInLane(ref ulong lane, int bitIndex)
    {
        var bit = 1UL << bitIndex;
        if ((lane & bit) != 0) return false;
        lane |= bit;
        return true;
    }

    /// <summary>
    /// Produces the immutable <see cref="ComponentMask"/> snapshot.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ComponentMask ToMask() => new(B0, B1, B2, B3, B4, B5, B6, B7);
}
