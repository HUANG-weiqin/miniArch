using System.Runtime.InteropServices;

namespace MiniArch;

/// <summary>
/// Finds entities whose <typeparamref name="TComponent"/> equals a key by scanning the
/// <see cref="World"/> on each read. No manual Add/Set/Remove sidecar calls needed.
/// </summary>
/// <typeparam name="TComponent">Component type used as bucket key. Must define value equality.</typeparam>
/// <remarks>
/// <para>
/// <b>Internal structure</b>: This type has no internal buffer. Each call to <see cref="Get"/>
/// scans the world for the requested key and writes matching entities into the
/// caller-provided span. The returned total match count lets the caller detect when
/// the span was too small and retry with a larger destination.
/// </para>
/// <para>
/// <b>Use when</b>: you need occasional lookups by component value (a few keys per frame)
/// and only need the entity handles. No build step required.
/// </para>
/// <para>
/// <b>Not for</b>: high-frequency per-frame indexing (thousands of keys) or component value reads.
/// For that, use <see cref="FrameLookup{TKey}"/> which pre-indexes once and then returns
/// zero-copy <see cref="RowRef"/> spans for any number of key queries.
/// </para>
/// <para>
/// <b>Freshness</b>: <see cref="Get"/> and <see cref="ContainsKey"/> perform a deterministic
/// scan of the current World for the <b>requested key only</b>, so results always reflect
/// the latest component values.
/// </para>
/// <para>
/// <b>Thread safety</b>: not thread-safe. Intended for single-threaded game-loop use.
/// </para>
/// </remarks>
public sealed class ComponentBucketQuery<TComponent>
    where TComponent : unmanaged, IEquatable<TComponent>
{
    private readonly World _world;
    private readonly QueryDescription _scope;

    /// <summary>
    /// Creates a query over all entities that have <typeparamref name="TComponent"/>.
    /// </summary>
    public ComponentBucketQuery(World world)
        : this(world, new QueryDescription().With<TComponent>())
    {
    }

    /// <summary>
    /// Creates a query over entities matching <paramref name="scope"/>.
    /// If <paramref name="scope"/> does not include <c>With&lt;TComponent&gt;()</c>,
    /// it is automatically added so the query can read the key component.
    /// </summary>
    public ComponentBucketQuery(World world, QueryDescription scope)
    {
        ArgumentNullException.ThrowIfNull(world);
        _world = world;

        // With<T>() is a no-op when the scope already requires the key component.
        _scope = scope.With<TComponent>();
    }

    /// <summary>
    /// Whether any entity currently has <typeparamref name="TComponent"/> equal to <paramref name="key"/>.
    /// </summary>
    public bool ContainsKey(TComponent key)
    {
        var query = _world.Query(in _scope);
        var chunks = query.GetChunks();

        foreach (var chunk in chunks)
        {
            var components = chunk.GetSpan<TComponent>();
            var count = chunk.Count;

            for (var i = 0; i < count; i++)
            {
                if (components[i].Equals(key))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes entities whose <typeparamref name="TComponent"/> value equals <paramref name="key"/>
    /// into <paramref name="destination"/> and returns the total number of matches.
    /// If <paramref name="destination"/> is too small, only the first
    /// <c>destination.Length</c> matches are written; pass an empty destination
    /// to count the matches only.
    /// </summary>
    /// <returns>
    /// The total number of matching entities, which may exceed
    /// <c>destination.Length</c>.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="destination"/> overlaps the queried key-component storage.
    /// </exception>
    public int Get(TComponent key, Span<Entity> destination)
    {
        var totalMatches = 0;
        var query = _world.Query(in _scope);
        var chunks = query.GetChunks();
        ThrowIfDestinationOverlapsKeyStorage(chunks, destination);

        foreach (var chunk in chunks)
        {
            var entities = chunk.GetEntities();
            var components = chunk.GetSpan<TComponent>();
            var count = chunk.Count;

            for (var i = 0; i < count; i++)
            {
                if (!components[i].Equals(key))
                    continue;

                if (totalMatches < destination.Length)
                    destination[totalMatches] = entities[i];
                totalMatches++;
            }
        }

        return totalMatches;
    }

    private static void ThrowIfDestinationOverlapsKeyStorage(
        ReadOnlySpan<ChunkView> chunks,
        Span<Entity> destination)
    {
        if (destination.IsEmpty)
            return;

        var destinationBytes = MemoryMarshal.AsBytes(destination);
        foreach (var chunk in chunks)
        {
            var componentBytes = MemoryMarshal.AsBytes(chunk.GetSpan<TComponent>());
            if (componentBytes.Overlaps(destinationBytes))
            {
                throw new ArgumentException(
                    "Destination must not overlap the queried component storage.",
                    nameof(destination));
            }
        }
    }
}
