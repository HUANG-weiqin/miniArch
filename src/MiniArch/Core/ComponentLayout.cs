using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniArch.Core;

/// <summary>
/// Reflection over a component type's value layout, shared by storage
/// admission and the <see cref="WorldSnapshot"/> field plan. Each caller keeps
/// its own admission rule and exception contract.
/// </summary>
internal static class ComponentLayout
{
    private static readonly ConcurrentDictionary<Type, bool> ManagedCache = new();
    private static readonly ConcurrentDictionary<Type, Type?> AutoLayoutCache = new();
    private static readonly MethodInfo IsManagedMethod = typeof(ComponentLayout)
        .GetMethod(nameof(IsManagedGeneric), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>Whether <paramref name="type"/> is or contains a managed reference.</summary>
    internal static bool IsManaged(Type type) =>
        GenericMethodCache.GetOrInvoke(ManagedCache, type, IsManagedMethod);

    /// <summary>
    /// Returns the first value type in the field graph of <paramref name="type"/>
    /// (itself included) that uses <see cref="LayoutKind.Auto"/>, or null.
    /// Reflection reports Auto for enums and primitives, but they have no
    /// fields to reorder, so they are exempt at every depth. An InlineArray is
    /// checked through its element field. Value-type layouts cannot be
    /// recursive, so the walk always ends.
    /// </summary>
    internal static Type? FindAutoLayout(Type type) =>
        AutoLayoutCache.GetOrAdd(type, static candidate =>
        {
            if (!candidate.IsValueType || candidate.IsPrimitive || candidate.IsEnum)
                return null;
            if (candidate.StructLayoutAttribute?.Value == LayoutKind.Auto)
                return candidate;
            foreach (var field in GetInstanceFields(candidate))
            {
                if (FindAutoLayout(field.FieldType) is { } auto)
                    return auto;
            }
            return null;
        });

    internal static FieldInfo[] GetInstanceFields(Type type) =>
        type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

    /// <summary>
    /// Gets the actual CLR managed offset of an instance field of a value
    /// type. Marshaling offsets differ from managed offsets for some field
    /// combinations (notably bool/byte), so this emits <c>ldflda</c> in a
    /// cold-path <see cref="DynamicMethod"/>. Reflection failures propagate.
    /// </summary>
    internal static long GetFieldOffset(Type ownerType, FieldInfo field)
    {
        var method = new DynamicMethod(
            $"FieldOffset_{ownerType.Name}_{field.Name}",
            typeof(IntPtr),
            Type.EmptyTypes,
            typeof(ComponentLayout).Module,
            skipVisibility: true)
        {
            InitLocals = true
        };
        var il = method.GetILGenerator();
        var owner = il.DeclareLocal(ownerType);
        il.Emit(OpCodes.Ldloca_S, owner);
        il.Emit(OpCodes.Ldflda, field);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Ldloca_S, owner);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ret);
        return ((Func<IntPtr>)method.CreateDelegate(typeof(Func<IntPtr>)))().ToInt64();
    }

    private static bool IsManagedGeneric<T>() =>
        RuntimeHelpers.IsReferenceOrContainsReferences<T>();
}
