namespace MiniArch;

/// <summary>
/// A pull-based watch that tracks value changes of component type <typeparamref name="TComponent"/>,
/// compared through the <typeparamref name="TValue"/> that <typeparamref name="THandler"/> projects
/// from it. To watch the component itself, use it as <typeparamref name="TValue"/> and return it
/// unchanged from <see cref="IChangeHandler{TComponent, TValue}.Project"/>.
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="Snapshot"/> to record a baseline. Then call <see cref="Diff"/> to discover
/// entities whose projected value has changed since the baseline. Multiple <see cref="Diff"/>
/// calls against the same baseline repeat the same callbacks.
/// </para>
/// <para>
/// A baseline applies only to the same <see cref="Entity.Id"/> and <see cref="Entity.Version"/>
/// generation. An entity without one is compared against <c>default</c>: it is reported, with
/// the old value <c>default</c>, only when its current projected value differs from <c>default</c>.
/// Entities removed or destroyed after <see cref="Snapshot"/> are not reported because the
/// current scan cannot find them.
/// </para>
/// <para>
/// A watch is not bound to the <see cref="World"/> that created it: <see cref="Snapshot"/> and
/// <see cref="Diff"/> scan the world they are given and match entities by
/// (<see cref="Entity.Id"/>, <see cref="Entity.Version"/>).
/// </para>
/// </remarks>
public sealed class ChangeWatch<TComponent, TValue, THandler>
    where TComponent : unmanaged
    where TValue : unmanaged, IEquatable<TValue>
    where THandler : struct, IChangeHandler<TComponent, TValue>
{
    private readonly QueryDescription _query;
    private THandler _handler;
    private EntityVersionSet _baseline = new();
    private TValue[] _oldValues = []; // By Entity.Id; meaningful only for baseline members.
    private Change[] _buffer = [];
    private bool _hasSnapshot;
    private bool _operationInProgress;

    private struct Change
    {
        internal Entity Entity;
        internal TValue OldValue;
        internal TValue NewValue;
    }

    internal ChangeWatch(QueryDescription query, THandler handler)
    {
        _query = query;
        _handler = handler;
    }

    /// <summary>
    /// Gets or sets the handler. Setting replaces the handler for subsequent
    /// <see cref="Diff"/> calls.
    /// </summary>
    public ref THandler Handler => ref _handler;

    /// <summary>
    /// Records a baseline snapshot of projected values for all entities matching the watch's query.
    /// Must be called before <see cref="Diff"/>.
    /// </summary>
    /// <remarks>
    /// Calling <see cref="Snapshot"/> again resets the baseline to the current world state.
    /// If snapshot collection fails, the partial baseline is discarded and a successful
    /// <see cref="Snapshot"/> is required before the next <see cref="Diff"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A Snapshot or Diff call is already in progress on this watch.</exception>
    public void Snapshot(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        BeginOperation();
        _hasSnapshot = false;

        try
        {
            _baseline.Clear();
            foreach (var chunk in world.Query(in _query).GetChunks())
            {
                var components = chunk.GetSpan<TComponent>();
                var entities = chunk.GetEntities();
                for (var i = 0; i < entities.Length; i++)
                {
                    var entity = entities[i];
                    var value = _handler.Project(in components[i]);
                    if ((uint)entity.Id >= (uint)_oldValues.Length)
                        Array.Resize(ref _oldValues, Math.Max(entity.Id + 1, _oldValues.Length * 2));
                    _oldValues[entity.Id] = value;
                    _baseline.Add(entity);
                }
            }

            _hasSnapshot = true;
        }
        finally
        {
            _operationInProgress = false;
        }
    }

    /// <summary>
    /// Scans the current world and calls <see cref="IChangeHandler{TComponent, TValue}.OnChange"/>
    /// for each entity whose projected value differs from the snapshot baseline.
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
                    "ChangeWatch.Diff requires a prior Snapshot call. Call Snapshot(World) before Diff.");

            // Collect before callbacks so handlers can mutate the world without invalidating the scan.
            var count = 0;
            foreach (var chunk in world.Query(in _query).GetChunks())
            {
                var components = chunk.GetSpan<TComponent>();
                var entities = chunk.GetEntities();
                for (var i = 0; i < entities.Length; i++)
                {
                    var entity = entities[i];
                    var oldValue = _baseline.Contains(entity) ? _oldValues[entity.Id] : default;
                    var newValue = _handler.Project(in components[i]);
                    if (oldValue.Equals(newValue))
                        continue;

                    if (count == _buffer.Length)
                        Array.Resize(ref _buffer, Math.Max(count + 1, _buffer.Length * 2));
                    _buffer[count++] = new Change { Entity = entity, OldValue = oldValue, NewValue = newValue };
                }
            }

            for (var i = 0; i < count; i++)
            {
                ref var change = ref _buffer[i];
                _handler.OnChange(world, change.Entity, in change.OldValue, in change.NewValue);
            }
        }
        finally
        {
            _operationInProgress = false;
        }
    }

    private void BeginOperation()
    {
        if (_operationInProgress)
            throw new InvalidOperationException(
                "ChangeWatch does not support nested Snapshot or Diff calls on the same watch.");

        _operationInProgress = true;
    }
}
