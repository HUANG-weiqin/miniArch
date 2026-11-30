using MiniArch.Core;

namespace MiniArchTests.UserApi;

/// <summary>
/// Tests for <see cref="ChangeWatch{TComponent, TValue, THandler}"/>: identity projections
/// (TValue = TComponent) and field projections (TValue projected from TComponent).
/// </summary>
public class ChangeWatchTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int Dx, int Dy);
    private readonly record struct Health(int Value);
    private readonly record struct AliveTag;

    // ── Handlers ─────────────────────────────────────────────────────

    private struct PositionHandler : IChangeHandler<Position, Position>
    {
        public List<(Entity Entity, Position Old, Position New)> Changes;

        public PositionHandler(int _)
        {
            Changes = new List<(Entity, Position, Position)>();
        }

        public Position Project(in Position component) => component;

        public void OnChange(World world, Entity entity, in Position oldValue, in Position newValue)
        {
            Changes.Add((entity, oldValue, newValue));
        }
    }

    private struct VelocityHandler : IChangeHandler<Velocity, Velocity>
    {
        public List<(Entity Entity, Velocity Old, Velocity New)> Changes;

        public VelocityHandler(int _)
        {
            Changes = new List<(Entity, Velocity, Velocity)>();
        }

        public Velocity Project(in Velocity component) => component;

        public void OnChange(World world, Entity entity, in Velocity oldValue, in Velocity newValue)
        {
            Changes.Add((entity, oldValue, newValue));
        }
    }

    private struct PositionXHandler : IChangeHandler<Position, int>
    {
        public int Changes;
        public int LastOld;
        public int LastNew;

        public int Project(in Position component) => component.X;

        public void OnChange(World world, Entity entity, in int oldValue, in int newValue)
        {
            Changes++;
            LastOld = oldValue;
            LastNew = newValue;
        }
    }

    private struct PositionYHandler : IChangeHandler<Position, int>
    {
        public int Changes;
        public int LastOld;
        public int LastNew;

        public int Project(in Position component) => component.Y;

        public void OnChange(World world, Entity entity, in int oldValue, in int newValue)
        {
            Changes++;
            LastOld = oldValue;
            LastNew = newValue;
        }
    }

    private sealed class ReentrantChangeState
    {
        public ChangeWatch<Position, Position, ReentrantChangeHandler>? Watch;
        public bool Reenter = true;
        public int CallCount;
    }

    private readonly struct ReentrantChangeHandler(ReentrantChangeState state) : IChangeHandler<Position, Position>
    {
        public Position Project(in Position component) => component;

        public void OnChange(World world, Entity entity, in Position oldValue, in Position newValue)
        {
            state.CallCount++;
            if (!state.Reenter)
                return;

            state.Reenter = false;
            state.Watch!.Diff(world);
        }
    }

    private sealed class ReplacingChangeState
    {
        public ChangeWatch<Position, Position, ReplacingChangeHandler>? Watch;
        public int FirstCalls;
        public int ReplacementCalls;
    }

    private readonly struct ReplacingChangeHandler(ReplacingChangeState state, bool replace) : IChangeHandler<Position, Position>
    {
        public Position Project(in Position component) => component;

        public void OnChange(World world, Entity entity, in Position oldValue, in Position newValue)
        {
            if (replace)
            {
                state.FirstCalls++;
                state.Watch!.Handler = new ReplacingChangeHandler(state, false);
            }
            else
            {
                state.ReplacementCalls++;
            }
        }
    }

    private sealed class ThrowingProjectionState
    {
        public bool Throw;
    }

    private readonly struct ThrowingProjectionHandler(ThrowingProjectionState state) : IChangeHandler<Position, int>
    {
        public int Project(in Position component)
        {
            if (state.Throw)
                throw new ApplicationException("Projection failed.");

            return component.X;
        }

        public void OnChange(World world, Entity entity, in int oldValue, in int newValue)
        {
        }
    }

    private sealed class ReentrantProjectionState
    {
        public ChangeWatch<Position, int, ReentrantProjectionHandler>? Watch;
        public World? World;
        public bool Reenter;
        public int Calls;
    }

    private readonly struct ReentrantProjectionHandler(ReentrantProjectionState state) : IChangeHandler<Position, int>
    {
        public int Project(in Position component)
        {
            if (state.Reenter)
            {
                state.Reenter = false;
                state.Watch!.Snapshot(state.World!);
            }
            return component.X;
        }

        public void OnChange(World world, Entity entity, in int oldValue, in int newValue) => state.Calls++;
    }

    private struct DestructiveHandler : IChangeHandler<Position, Position>
    {
        public Position Project(in Position component) => component;

        // Destroy the entity reporting the change: must not corrupt Diff iteration.
        public void OnChange(World world, Entity entity, in Position oldValue, in Position newValue) => world.Destroy(entity);
    }

    private struct AddingHandler : IChangeHandler<Position, Position>
    {
        public Position Project(in Position component) => component;

        // Move the entity to another archetype: must not corrupt Diff iteration.
        public void OnChange(World world, Entity entity, in Position oldValue, in Position newValue) => world.Add(entity, new Velocity(1, 1));
    }

    private static ChangeWatch<Position, Position, PositionHandler> WatchPositions(World world)
    {
        var watch = world.Watch<Position, Position, PositionHandler>();
        watch.Handler = new PositionHandler(0);
        return watch;
    }

    // ── Which writes are captured ───────────────────────────────────
    // CommandStream Set is covered by CrossFeatureParityTests.X_CommandStream_Watch_ValueChangesPicksUpCommandStreamSet.

    [Fact]
    public void Watch_captures_direct_World_Set()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e, new Position(10, 20));

        watch.Diff(world);
        Assert.Equal([(e, new Position(0, 0), new Position(10, 20))], watch.Handler.Changes);
    }

    [Fact]
    public void Watch_captures_GetRef_direct_write()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        ref var position = ref world.GetRef<Position>(e);
        position = new Position(7, 8);

        watch.Diff(world);
        Assert.Equal([(e, new Position(0, 0), new Position(7, 8))], watch.Handler.Changes);
    }

    [Fact]
    public void Watch_captures_chunk_span_direct_write()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        foreach (var chunk in world.Query(new QueryDescription().With<Position>()).GetChunks())
        {
            chunk.GetSpan<Position>()[0] = new Position(9, 10);
            break;
        }

        watch.Diff(world);
        Assert.Equal([(e, new Position(0, 0), new Position(9, 10))], watch.Handler.Changes);
    }

    [Fact]
    public void Watch_does_not_retroactively_capture_writes_before_Snapshot()
    {
        using var world = new World();
        var e = world.Create(new Position(0, 0));
        world.Set(e, new Position(10, 20));
        var watch = WatchPositions(world);
        watch.Snapshot(world); // baseline at (10,20)

        world.Set(e, new Position(30, 40));
        watch.Diff(world);

        Assert.Equal([(e, new Position(10, 20), new Position(30, 40))], watch.Handler.Changes);
    }

    [Fact]
    public void BUG_Replay_existing_entity_add_then_set_tracks_value_from_add_baseline()
    {
        var hostA = new World();
        var eA = hostA.Create(new Position(0, 0));
        var cs = new CommandStream(hostA);
        cs.Add(eA, new Velocity(1, 1));
        cs.Set(eA, new Velocity(2, 2));
        var delta = cs.Snapshot();

        var hostB = new World();
        hostB.Create(new Position(0, 0));
        var watch = hostB.Watch<Velocity, Velocity, VelocityHandler>();
        watch.Handler = new VelocityHandler(0);
        watch.Snapshot(hostB);

        new CommandStream(hostB).Replay(delta);
        watch.Diff(hostB);

        // The entity had no Velocity at Snapshot, so one change is reported.
        Assert.Single(watch.Handler.Changes);
    }

    // ── Net value diff ───────────────────────────────────────────────

    [Fact]
    public void Empty_world_Diff_reports_nothing()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        watch.Snapshot(world);
        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Watch_same_entity_multiple_sets_keeps_first_old_and_latest_new()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e, new Position(1, 1));
        world.Set(e, new Position(2, 3));

        watch.Diff(world);
        Assert.Equal([(e, new Position(0, 0), new Position(2, 3))], watch.Handler.Changes);
    }

    [Fact]
    public void Watch_ignores_noop_set()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(5, 10));
        watch.Snapshot(world);

        world.Set(e, new Position(5, 10));
        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Watch_removes_change_when_value_returns_to_original()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e, new Position(10, 20));
        world.Set(e, new Position(0, 0)); // revert

        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Watch_partial_revert_keeps_other_entities()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e1 = world.Create(new Position(0, 0));
        var e2 = world.Create(new Position(100, 100));
        watch.Snapshot(world);

        world.Set(e1, new Position(10, 20));
        world.Set(e2, new Position(200, 200));
        world.Set(e1, new Position(0, 0)); // e1 reverts

        watch.Diff(world);
        Assert.Equal(e2, Assert.Single(watch.Handler.Changes).Entity);
    }

    [Fact]
    public void Projection_reports_only_projected_field_changes()
    {
        using var world = new World();
        var watch = world.Watch<Position, int, PositionXHandler>();
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e, new Position(0, 100)); // Y is not projected
        watch.Diff(world);
        Assert.Equal(0, watch.Handler.Changes);

        world.Set(e, new Position(50, 100)); // X is projected
        watch.Diff(world);
        Assert.Equal(1, watch.Handler.Changes);
        Assert.Equal(0, watch.Handler.LastOld);
        Assert.Equal(50, watch.Handler.LastNew);
    }

    // ── Membership ───────────────────────────────────────────────────

    [Fact]
    public void Component_removed_after_Snapshot_is_not_reported()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e, new Position(10, 20));
        world.Remove<Position>(e); // entity no longer matches the query

        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Destroyed_entity_is_not_reported_by_later_Diff()
    {
        using var world = new World(entityCapacity: 1);
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e, new Position(10, 20));
        watch.Diff(world);
        Assert.Single(watch.Handler.Changes);

        world.Destroy(e);
        watch.Diff(world);
        Assert.Single(watch.Handler.Changes); // no new entry for the destroyed entity
    }

    [Fact]
    public void ChangeWatch_new_Snapshot_forgets_entities_that_left_the_query()
    {
        using var world = new World();
        var watch = world.Watch<Position, Position, PositionHandler>();
        var e = world.Create(new Position(5, 5));
        watch.Snapshot(world);
        world.Remove<Position>(e);
        watch.Snapshot(world);
        world.Add(e, new Position(5, 5));

        watch.Handler = new PositionHandler(0);
        watch.Diff(world);

        Assert.Equal([(e, default(Position), new Position(5, 5))], watch.Handler.Changes);
    }

    [Fact]
    public void BUG_ChangeWatch_explicit_filter_requires_watched_component()
    {
        using var world = new World();
        var healthOnly = world.Create(new Health(100));
        var tracked = world.Create(new Position(1, 2), new Health(100));
        var watch = world.Watch<Position, Position, PositionHandler>(new QueryDescription().With<Health>());
        watch.Handler = new PositionHandler(0);

        watch.Snapshot(world);
        world.Set(tracked, new Position(3, 4));
        watch.Diff(world);

        Assert.True(world.IsAlive(healthOnly));
        Assert.Equal(tracked, Assert.Single(watch.Handler.Changes).Entity);
    }

    [Fact]
    public void BUG_projected_ChangeWatch_explicit_filter_requires_watched_component()
    {
        using var world = new World();
        world.Create(new AliveTag());
        var tracked = world.Create(new Position(10, 20), new AliveTag());
        var watch = world.Watch<Position, int, PositionXHandler>(new QueryDescription().With<AliveTag>());

        watch.Snapshot(world);
        world.Set(tracked, new Position(30, 20));
        watch.Diff(world);

        Assert.Equal(1, watch.Handler.Changes);
        Assert.Equal(10, watch.Handler.LastOld);
        Assert.Equal(30, watch.Handler.LastNew);
    }

    [Fact]
    public void BUG_ChangeWatch_recycled_entity_does_not_inherit_previous_generation_baseline()
    {
        using var world = new World(entityCapacity: 1);
        var watch = WatchPositions(world);
        var e1 = world.Create(new Position(0, 0));
        watch.Snapshot(world);

        world.Set(e1, new Position(1, 1));
        watch.Diff(world);
        Assert.Single(watch.Handler.Changes);

        // Fresh handler: the new baseline should only produce the next diff
        watch.Handler = new PositionHandler(0);
        watch.Snapshot(world); // re-baseline
        world.Destroy(e1);

        var e2 = world.Create(new Position(100, 100));
        Assert.Equal(e1.Id, e2.Id);
        Assert.NotEqual(e1, e2);

        watch.Diff(world);
        Assert.Equal([(e2, default(Position), new Position(100, 100))], watch.Handler.Changes);
    }

    [Fact]
    public void BUG_ProjectedChangeWatch_recycled_entity_does_not_inherit_previous_generation_baseline()
    {
        using var world = new World(entityCapacity: 1);
        var watch = world.Watch<Position, int, PositionXHandler>();
        var e1 = world.Create(new Position(10, 20));
        watch.Snapshot(world);
        world.Destroy(e1);
        world.Create(new Position(99, 99));
        watch.Diff(world);

        Assert.Equal(1, watch.Handler.Changes);
        Assert.Equal(0, watch.Handler.LastOld);
        Assert.Equal(99, watch.Handler.LastNew);
    }

    [Fact]
    public void Watch_handles_world_growth_after_arming()
    {
        using var world = new World(entityCapacity: 64);
        var watch = WatchPositions(world);

        Entity e1 = default;
        for (var i = 0; i < 65; i++)
            e1 = world.Create(new Position(i, i));

        watch.Snapshot(world);
        world.Set(e1, new Position(11, 11));

        watch.Diff(world);
        Assert.Equal([(e1, new Position(64, 64), new Position(11, 11))], watch.Handler.Changes);
    }

    // ── Baseline lifecycle ──────────────────────────────────────────

    [Fact]
    public void Multiple_Diffs_same_baseline_repeat()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);
        world.Set(e, new Position(10, 20));

        watch.Diff(world);
        Assert.Single(watch.Handler.Changes);

        watch.Diff(world); // repeat
        Assert.Equal(2, watch.Handler.Changes.Count);
    }

    [Fact]
    public void Snapshot_again_rebaselines()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        var e = world.Create(new Position(0, 0));
        watch.Snapshot(world);
        world.Set(e, new Position(10, 20));
        watch.Snapshot(world); // re-baseline

        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);

        world.Set(e, new Position(30, 40));
        watch.Diff(world);
        Assert.Equal([(e, new Position(10, 20), new Position(30, 40))], watch.Handler.Changes);
    }

    [Fact]
    public void Different_types_remain_independent()
    {
        using var world = new World();
        var watchPos = WatchPositions(world);
        var watchVel = world.Watch<Velocity, Velocity, VelocityHandler>();
        watchVel.Handler = new VelocityHandler(0);
        var e = world.Create(new Position(0, 0), new Velocity(1, 2));

        watchPos.Snapshot(world);
        watchVel.Snapshot(world);
        world.Set(e, new Position(10, 20));
        world.Set(e, new Velocity(30, 40));

        watchPos.Diff(world);
        Assert.Equal([(e, new Position(0, 0), new Position(10, 20))], watchPos.Handler.Changes);

        watchVel.Diff(world);
        Assert.Equal([(e, new Velocity(1, 2), new Velocity(30, 40))], watchVel.Handler.Changes);
    }

    [Fact]
    public void Independent_projections_of_one_component_are_isolated()
    {
        using var world = new World();
        var watchX = world.Watch<Position, int, PositionXHandler>();
        var watchY = world.Watch<Position, int, PositionYHandler>();
        var e = world.Create(new Position(10, 20));
        watchX.Snapshot(world);
        watchY.Snapshot(world);

        world.Set(e, new Position(30, 40)); // X and Y both change

        watchX.Diff(world);
        Assert.Equal(1, watchX.Handler.Changes);
        Assert.Equal(10, watchX.Handler.LastOld);
        Assert.Equal(30, watchX.Handler.LastNew);
        Assert.Equal(0, watchY.Handler.Changes);

        watchY.Diff(world);
        Assert.Equal(1, watchY.Handler.Changes);
        Assert.Equal(20, watchY.Handler.LastOld);
        Assert.Equal(40, watchY.Handler.LastNew);
    }

    [Fact]
    public void BUG_failed_projected_Snapshot_invalidates_partial_baseline_and_recovers()
    {
        using var world = new World();
        var state = new ThrowingProjectionState();
        var watch = world.Watch<Position, int, ThrowingProjectionHandler>();
        watch.Handler = new ThrowingProjectionHandler(state);
        var entity = world.Create(new Position(10, 20));
        watch.Snapshot(world);
        world.Set(entity, new Position(30, 40));

        state.Throw = true;
        Assert.Throws<ApplicationException>(() => watch.Snapshot(world));
        state.Throw = false;

        Assert.Throws<InvalidOperationException>(() => watch.Diff(world));

        watch.Snapshot(world);
        watch.Diff(world);
    }

    // ── Re-entrancy and callbacks that mutate ───────────────────────

    [Fact]
    public void BUG_ChangeWatch_reentrant_Diff_throws_and_recovers()
    {
        using var world = new World();
        var state = new ReentrantChangeState();
        var watch = world.Watch<Position, Position, ReentrantChangeHandler>();
        watch.Handler = new ReentrantChangeHandler(state);
        state.Watch = watch;
        var entity = world.Create(new Position(0, 0));
        watch.Snapshot(world);
        world.Set(entity, new Position(1, 1));

        Assert.Throws<InvalidOperationException>(() => watch.Diff(world));

        watch.Diff(world);
        Assert.Equal(2, state.CallCount);
    }

    [Fact]
    public void Projected_reentrant_Snapshot_during_projection_preserves_baseline_and_recovers()
    {
        using var world = new World();
        var state = new ReentrantProjectionState { World = world };
        var watch = world.Watch<Position, int, ReentrantProjectionHandler>();
        state.Watch = watch;
        watch.Handler = new ReentrantProjectionHandler(state);
        var entity = world.Create(new Position(1, 0));
        watch.Snapshot(world);
        world.Set(entity, new Position(2, 0));
        state.Reenter = true;

        Assert.Throws<InvalidOperationException>(() => watch.Diff(world));
        watch.Diff(world);
        Assert.Equal(1, state.Calls);
    }

    [Fact]
    public void ChangeWatch_handler_replacement_during_dispatch_applies_to_next_entry()
    {
        using var world = new World();
        var state = new ReplacingChangeState();
        var watch = world.Watch<Position, Position, ReplacingChangeHandler>();
        state.Watch = watch;
        watch.Handler = new ReplacingChangeHandler(state, true);
        var first = world.Create(new Position(1, 1));
        var second = world.Create(new Position(2, 2));
        watch.Snapshot(world);
        world.Set(first, new Position(3, 3));
        world.Set(second, new Position(4, 4));

        watch.Diff(world);

        Assert.Equal(1, state.FirstCalls);
        Assert.Equal(1, state.ReplacementCalls);
    }

    [Fact]
    public void ChangeWatch_OnChange_can_destroy_entity_without_corrupting_iteration()
    {
        using var world = new World();
        var watch = world.Watch<Position, Position, DestructiveHandler>();
        var e1 = world.Create(new Position(0, 0));
        var e2 = world.Create(new Position(1, 1));
        watch.Snapshot(world);
        world.Set(e1, new Position(10, 10));
        world.Set(e2, new Position(20, 20));

        watch.Diff(world);
    }

    [Fact]
    public void ChangeWatch_OnChange_can_add_component_without_corrupting_iteration()
    {
        using var world = new World();
        var watch = world.Watch<Position, Position, AddingHandler>();
        var e1 = world.Create(new Position(0, 0));
        var e2 = world.Create(new Position(1, 1));
        watch.Snapshot(world);
        world.Set(e1, new Position(10, 10));
        world.Set(e2, new Position(20, 20));

        watch.Diff(world);
    }

    // ── Argument and lifecycle guards ───────────────────────────────

    [Fact]
    public void Diff_before_Snapshot_throws()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        Assert.Throws<InvalidOperationException>(() => watch.Diff(world));
    }

    [Fact]
    public void Snapshot_null_world_throws()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        Assert.Throws<ArgumentNullException>(() => watch.Snapshot(null!));
    }

    [Fact]
    public void Diff_null_world_throws()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        watch.Snapshot(world);
        Assert.Throws<ArgumentNullException>(() => watch.Diff(null!));
    }

    [Fact]
    public void Diff_null_before_Snapshot_throws_ArgumentNullException()
    {
        using var world = new World();
        var watch = WatchPositions(world);
        Assert.Throws<ArgumentNullException>(() => watch.Diff(null!));
    }

    [Fact]
    public void Snapshot_after_world_dispose_throws()
    {
        var world = new World();
        var watch = WatchPositions(world);
        world.Dispose();
        Assert.Throws<ObjectDisposedException>(() => watch.Snapshot(world));
    }

    [Fact]
    public void Diff_after_world_dispose_throws()
    {
        var world = new World();
        var watch = WatchPositions(world);
        watch.Snapshot(world);
        world.Dispose();
        Assert.Throws<ObjectDisposedException>(() => watch.Diff(world));
    }
}
