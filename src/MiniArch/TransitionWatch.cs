namespace MiniArch;

/// <summary>
/// A pull-based watch that tracks structural transitions (entities entering or exiting
/// a query filter) by comparing the current world against the last <see cref="Snapshot"/>.
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="Snapshot"/> to record which entities match the filter. Then call
/// <see cref="Diff"/> to discover entities that entered or exited since the snapshot.
/// </para>
/// <para>
/// Exited transitions report the entity version at snapshot time. Entered transitions
/// report the current entity version.
/// </para>
/// <para>
/// If an entity is destroyed and a new entity is created at the same id (with the same
/// filter match), the old generation exits and the new generation enters.
/// </para>
/// <para>
/// Membership is a dense version array keyed by <see cref="Entity.Id"/> (0 = absent;
/// live versions start at 1) plus the member list, which also resets the array at the
/// start of the next Snapshot or Diff. After warmup, Snapshot and Diff allocate nothing.
/// </para>
/// <para>
/// A watch is not bound to the <see cref="World"/> that created it: <see cref="Snapshot"/> and
/// <see cref="Diff"/> scan the world they are given and match entities by
/// (<see cref="Entity.Id"/>, <see cref="Entity.Version"/>).
/// </para>
/// </remarks>
public sealed class TransitionWatch<THandler>
    where THandler : struct, ITransitionHandler
{
    private readonly QueryDescription _query;
    private THandler _handler;
    private EntityVersionSet _snapshot = new();
    private EntityVersionSet _current = new();
    private Transition[] _buffer = [];
    private bool _hasSnapshot;
    private bool _operationInProgress;

    private struct Transition
    {
        internal Entity Entity;
        internal TransitionKind Kind;
    }

    internal TransitionWatch(QueryDescription query, THandler handler)
    {
        _query = query;
        _handler = handler;
    }

    /// <summary>
    /// Gets or sets the handler.
    /// </summary>
    public ref THandler Handler => ref _handler;

    /// <summary>
    /// Records which entities currently match the watch's query filter.
    /// Must be called before <see cref="Diff"/>.
    /// </summary>
    /// <remarks>
    /// If snapshot collection fails, the partial baseline is discarded and a successful
    /// Snapshot is required before the next <see cref="Diff"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A Snapshot or Diff call is already in progress on this watch.</exception>
    public void Snapshot(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        BeginOperation();
        _hasSnapshot = false;

        try
        {
            _snapshot.Clear();
            foreach (var chunk in world.Query(in _query).GetChunks())
            {
                var entities = chunk.GetEntities();
                for (var i = 0; i < entities.Length; i++)
                    _snapshot.Add(entities[i]);
            }

            _hasSnapshot = true;
        }
        finally
        {
            _operationInProgress = false;
        }
    }

    /// <summary>
    /// Scans the current world and calls <see cref="ITransitionHandler.OnChange"/>
    /// for each entity that entered or exited the filter since the snapshot.
    /// </summary>
    /// <exception cref="InvalidOperationException">No snapshot exists, or a Snapshot or Diff call is already in progress on this watch.</exception>
    public void Diff(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        BeginOperation();

        try
        {
            if (!_hasSnapshot)
                throw new InvalidOperationException(
                    "TransitionWatch.Diff requires a prior Snapshot call. Call Snapshot(World) before Diff.");

            // Phase 1: collect the current members.
            _current.Clear();
            foreach (var chunk in world.Query(in _query).GetChunks())
            {
                var entities = chunk.GetEntities();
                for (var i = 0; i < entities.Length; i++)
                    _current.Add(entities[i]);
            }

            // Phase 2: snapshot members missing now exited; current members missing from the snapshot entered.
            var count = 0;
            foreach (var entity in _snapshot.Members)
            {
                if (!_current.Contains(entity))
                    Append(ref count, entity, TransitionKind.Exited);
            }

            foreach (var entity in _current.Members)
            {
                if (!_snapshot.Contains(entity))
                    Append(ref count, entity, TransitionKind.Entered);
            }

            // Phase 3: dispatch from the collected buffer, so handlers may mutate the world.
            for (var i = 0; i < count; i++)
            {
                ref var transition = ref _buffer[i];
                _handler.OnChange(world, transition.Entity, transition.Kind);
            }
        }
        finally
        {
            _operationInProgress = false;
        }
    }

    private void Append(ref int count, Entity entity, TransitionKind kind)
    {
        if (count == _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(count + 1, _buffer.Length * 2));
        _buffer[count++] = new Transition { Entity = entity, Kind = kind };
    }

    private void BeginOperation()
    {
        if (_operationInProgress)
            throw new InvalidOperationException(
                "TransitionWatch does not support nested Snapshot or Diff calls on the same watch.");

        _operationInProgress = true;
    }
}
