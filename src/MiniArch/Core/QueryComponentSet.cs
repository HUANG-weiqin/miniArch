namespace MiniArch.Core;

internal readonly struct QueryComponentSet
{
    private readonly ComponentType[] _components;

    private QueryComponentSet(ComponentType[] components)
    {
        _components = components;
    }

    public static QueryComponentSet Empty { get; } = new(Array.Empty<ComponentType>());

    public int Count => Components.Length;

    public ReadOnlySpan<ComponentType> AsSpan() => Components;

    internal static QueryComponentSet CreateFrom(ComponentType[] components)
    {
        if (components.Length == 0)
        {
            return Empty;
        }

        if (components.Length > 1)
        {
            var uniqueCount = SpanSorting.SortAndDeduplicate(components.AsSpan());
            if (uniqueCount != components.Length)
            {
                Array.Resize(ref components, uniqueCount);
            }
        }

        return new QueryComponentSet(components);
    }

    private ComponentType[] Components => _components ?? Array.Empty<ComponentType>();
}
