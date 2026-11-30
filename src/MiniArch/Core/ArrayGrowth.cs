using System.Runtime.CompilerServices;

namespace MiniArch.Core;

/// <summary>
/// The one growth policy for buffers that grow by appending or by indexing past
/// their end: at least double, never below a minimum length, capped at
/// <see cref="Array.MaxLength"/>. Exact-size buffers (rollback captures, restore
/// targets) and archetype storage, whose growth shapes the chunk layout, size
/// themselves.
/// </summary>
internal static class ArrayGrowth
{
    /// <summary>
    /// Ensures <paramref name="array"/> holds at least <paramref name="length"/>
    /// elements, growing it to <see cref="NextLength"/> and keeping its contents.
    /// The check inlines; the growth does not.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EnsureLength<T>(ref T[] array, int length, int minLength)
    {
        if (length > array.Length)
            Grow(ref array, length, minLength);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Grow<T>(ref T[] array, int length, int minLength) =>
        Array.Resize(ref array, NextLength(array.Length, length, minLength));

    /// <summary>
    /// The length a buffer of <paramref name="currentLength"/> elements grows to
    /// so that it holds <paramref name="length"/>: double the current length
    /// (capped at <see cref="Array.MaxLength"/>), at least
    /// <paramref name="minLength"/>, and at least <paramref name="length"/>.
    /// For callers that grow several parallel arrays together or fill new slots.
    /// </summary>
    public static int NextLength(int currentLength, int length, int minLength) =>
        Math.Max(length, Math.Max(minLength, (int)Math.Min(2L * currentLength, Array.MaxLength)));
}
