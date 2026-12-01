using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace MiniArch.Core;

internal static class ComponentSizeCache
{
    private static readonly ConcurrentDictionary<Type, int> Cache = new();

    private static readonly MethodInfo SizeOfMethod = typeof(ComponentSizeCache)
        .GetMethod(nameof(SizeOfGeneric), BindingFlags.Static | BindingFlags.NonPublic)!;

    // Sizes by registered component id; 0 means not cached yet (every size is
    // at least 1). Published copy-on-write under s_gate, read without locking.
    private static int[] s_sizeById = [];
    private static readonly object s_gate = new();

    public static int GetSize(Type componentType) => GenericMethodCache.GetOrInvoke(Cache, componentType, SizeOfMethod);

    /// <summary>
    /// Size of a registered component id; false when the id is not registered.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetSize(ComponentType id, out int size)
    {
        var sizes = Volatile.Read(ref s_sizeById);
        if ((uint)id.Value < (uint)sizes.Length)
        {
            size = sizes[id.Value];
            if (size != 0)
                return true;
        }

        return TryGetSizeSlow(id, out size);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryGetSizeSlow(ComponentType id, out int size)
    {
        if (!ComponentRegistry.Shared.TryGetType(id, out var type))
        {
            size = 0;
            return false;
        }

        size = GetSize(type);
        lock (s_gate)
        {
            var sizes = s_sizeById;
            if (id.Value >= sizes.Length)
            {
                var grown = new int[Math.Max(id.Value + 1, ComponentRegistry.Shared.ComponentTypeCount)];
                sizes.CopyTo(grown, 0);
                sizes = grown;
            }
            else
            {
                sizes = (int[])sizes.Clone();
            }

            sizes[id.Value] = size;
            Volatile.Write(ref s_sizeById, sizes);
        }

        return true;
    }

    private static int SizeOfGeneric<T>() => Unsafe.SizeOf<T>();
}
