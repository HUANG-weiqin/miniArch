using System.Runtime.CompilerServices;

namespace MiniArch.Core;

/// <summary>
/// Sorted set of component ids.
/// </summary>
internal sealed class Signature : IEquatable<Signature>
{
    private readonly ComponentType[] _components;
    private readonly int _hashCode;
    private readonly ComponentMask _componentMask;

    /// <summary>
    /// Gets the empty signature.
    /// </summary>
    public static Signature Empty { get; } = new(Array.Empty<ComponentType>(), isNormalized: true);

    /// <summary>
    /// Creates a normalized signature from components.
    /// </summary>
    public Signature(params ComponentType[] components)
    {
        _components = Normalize(components);
        _hashCode = ComputeHashCode(_components);
        _componentMask = ComputeMask(_components);
    }

    private Signature(ComponentType[] components, bool isNormalized)
    {
        _components = components.Length == 0 ? Array.Empty<ComponentType>() : components;
        _hashCode = ComputeHashCode(_components);
        _componentMask = ComputeMask(_components);
    }

    /// <summary>
    /// Creates a signature from a pre-normalized array.
    /// <para><b>Pre-condition:</b> <paramref name="components"/> must already be
    /// sorted and deduplicated.  This constructor stores the reference directly
    /// — it does NOT copy, sort, or dedup.</para>
    /// <para>If callers cannot guarantee sorted+duduplicated input, use
    /// <c>new Signature(components)</c> (the public constructor) which fully
    /// normalizes a copy.</para>
    /// </summary>
    internal static Signature CreateNormalized(ComponentType[] components)
    {
        return components.Length == 0 ? Empty : new Signature(components, isNormalized: true);
    }

    /// <summary>
    /// Gets the component count.
    /// </summary>
    public int Count => _components.Length;

    /// <summary>
    /// Gets the component span.
    /// </summary>
    public ReadOnlySpan<ComponentType> AsSpan() => _components;

    /// <summary>
    /// Gets a 512-bit bitmask (8 × ulong) where bit i is set if a component
    /// with id i is present. Accurate for component ids 0..511; ids ≥ 512
    /// are not represented in the mask (they fall back to array search in
    /// <see cref="Contains"/>).
    /// </summary>
    internal ComponentMask ComponentMask => _componentMask;

    /// <summary>
    /// Returns whether the signature contains a component.
    /// Uses the 512-bit mask for ids 0..511; falls back to array search for ids ≥ 512.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(ComponentType component)
    {
        var id = component.Value;
        return (uint)id < 512
            ? _componentMask.HasBit(id)
            : ContainsSlow(component);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ContainsSlow(ComponentType component)
    {
        var c = _components;
        if (c.Length <= 4)
        {
            for (var i = 0; i < c.Length; i++)
            {
                if (c[i] == component)
                {
                    return true;
                }
            }

            return false;
        }

        return Array.BinarySearch(c, component) >= 0;
    }

    /// <summary>
    /// Returns a signature with one component added.
    /// </summary>
    public Signature Add(ComponentType component)
    {
        var index = Array.BinarySearch(_components, component);
        if (index >= 0)
        {
            return this;
        }

        index = ~index;
        var next = new ComponentType[_components.Length + 1];
        Array.Copy(_components, 0, next, 0, index);
        next[index] = component;
        Array.Copy(_components, index, next, index + 1, _components.Length - index);
        return new Signature(next, isNormalized: true);
    }

    /// <summary>
    /// Returns a signature with one component removed.
    /// </summary>
    public Signature Remove(ComponentType component)
    {
        var index = Array.BinarySearch(_components, component);
        if (index < 0)
        {
            return this;
        }

        var next = new ComponentType[_components.Length - 1];
        Array.Copy(_components, 0, next, 0, index);
        Array.Copy(_components, index + 1, next, index, _components.Length - index - 1);
        return new Signature(next, isNormalized: true);
    }

    /// <summary>
    /// Compares two signatures by value.
    /// </summary>
    public bool Equals(Signature? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || _hashCode != other._hashCode || _components.Length != other._components.Length)
        {
            return false;
        }

        for (var i = 0; i < _components.Length; i++)
        {
            if (_components[i] != other._components[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Compares against an object.
    /// </summary>
    public override bool Equals(object? obj) => obj is Signature other && Equals(other);

    /// <summary>
    /// Gets the cached hash code.
    /// </summary>
    public override int GetHashCode() => _hashCode;

    // Sorted, deduplicated copy; the caller's array is never modified.
    private static ComponentType[] Normalize(ComponentType[] components)
    {
        if (components.Length == 0)
            return Array.Empty<ComponentType>();

        var normalized = (ComponentType[])components.Clone();
        var uniqueCount = SpanSorting.SortAndDeduplicate(normalized);
        return uniqueCount == normalized.Length ? normalized : normalized[..uniqueCount];
    }

    private static int ComputeHashCode(ReadOnlySpan<ComponentType> components) =>
        SpanSorting.CombineHashCodes(components);

    private static ComponentMask ComputeMask(ReadOnlySpan<ComponentType> components)
    {
        var builder = new MaskBuilder();
        for (var i = 0; i < components.Length; i++)
        {
            builder.SetBit(components[i].Value);
        }
        return builder.ToMask();
    }
}
