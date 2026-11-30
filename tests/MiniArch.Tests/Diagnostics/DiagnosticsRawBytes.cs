using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniArch.Core;

namespace MiniArchTests.Diagnostics;

/// <summary>
/// Writes raw component bytes that the public API cannot produce, such as
/// non-zero CLR padding or a bool stored as 0xFF.
/// </summary>
internal static class DiagnosticsRawBytes
{
    internal static void Set<T>(World world, Entity entity, int offset, byte value) where T : unmanaged =>
        Fill<T>(world, entity, offset, offset + 1, value);

    internal static void Fill<T>(World world, Entity entity, int start, int end, byte value) where T : unmanaged
    {
        Assert.True(world.TryGetLocation(entity, out var location));
        var column = location.Archetype!.GetComponentIndex(ComponentRegistry.Shared.GetOrCreate<T>());
        var bytes = location.Archetype.GetComponentBytes(column, location.RowIndex);
        Assert.InRange(start, 0, end);
        Assert.InRange(end, start, bytes.Length);
        ref var first = ref MemoryMarshal.GetReference(bytes);
        for (var offset = start; offset < end; offset++)
            Unsafe.Add(ref first, offset) = value;
    }
}
