using MiniArch.Core;

namespace MiniArchTests.UserApi;

/// <summary>
/// Tests for <see cref="TransitionWatch{THandler}"/>: entities entering and exiting a filter
/// between Snapshot and Diff, whichever path (direct API, Submit, Replay) changed them.
/// </summary>
public class TransitionWatchTests
{
    private readonly record struct HP(int Value);
    private readonly record struct Dead;
    private readonly record struct Enemy;
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int Dx, int Dy);

    private struct TransitionRecorder : ITransitionHandler
    {
        public List<(Entity, TransitionKind)> Changes;

        public TransitionRecorder(int _)
        {
            Changes = new List<(Entity, TransitionKind)>();
        }

        public void OnChange(World world, Entity entity, TransitionKind kind)
        {
            Changes.Add((entity, kind));
        }
    }

    private sealed class ReentrantTransitionState
    {
        public TransitionWatch<ReentrantTransitionHandler>? Watch;
        public bool Reenter = true;
        public int CallCount;
    }

    private readonly struct ReentrantTransitionHandler(ReentrantTransitionState state) : ITransitionHandler
    {
        public void OnChange(World world, Entity entity, TransitionKind kind)
        {
            state.CallCount++;
            if (!state.Reenter)
                return;

            state.Reenter = false;
            state.Watch!.Diff(world);
        }
    }

    private static TransitionWatch<TransitionRecorder> Track(World world, QueryDescription filter)
    {
        var watch = world.Watch<TransitionRecorder>(filter);
        watch.Handler = new TransitionRecorder(0);
        return watch;
    }

    private static TransitionWatch<TransitionRecorder> TrackHP(World world) =>
        Track(world, new QueryDescription().With<HP>());

    // ── Filter validation ───────────────────────────────────────────

    [Fact]
    public void Empty_filter_throws()
    {
        using var world = new World();
        var ex = Assert.Throws<ArgumentException>(() => world.Watch<TransitionRecorder>(new QueryDescription()));
        Assert.Contains("requires at least one component", ex.Message);
        Assert.Contains("With<T>()", ex.Message);
    }

    [Fact]
    public void Without_only_filter_is_accepted()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().Without<Dead>());
        watch.Snapshot(world);
        var e = world.Create(new HP(100));
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void WithAny_only_filter_is_accepted()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().WithAny<HP>());
        watch.Snapshot(world);
        var e = world.Create(new HP(100));
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    // ── Enter / exit by structural change ───────────────────────────

    [Fact]
    public void Changes_before_Snapshot_are_not_reported()
    {
        using var world = new World();
        world.Create(new HP(1));
        var e = world.Create(new HP(2));
        world.Add(e, new Dead());
        world.Destroy(e);

        var watch = TrackHP(world);
        watch.Snapshot(world);
        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Create_of_matching_entity_enters()
    {
        using var world = new World();
        var watch = TrackHP(world);
        watch.Snapshot(world);
        var e = world.Create(new HP(100));
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void Destroy_of_matching_entity_exits()
    {
        using var world = new World();
        var watch = TrackHP(world);
        var e = world.Create(new HP(100));
        watch.Snapshot(world);
        world.Destroy(e);
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Exited)], watch.Handler.Changes);
    }

    [Fact]
    public void Add_of_required_component_enters()
    {
        using var world = new World();
        var watch = TrackHP(world);
        var e = world.CreateEmpty();
        watch.Snapshot(world);
        world.Add(e, new HP(50));
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void Remove_of_required_component_exits()
    {
        using var world = new World();
        var watch = TrackHP(world);
        var e = world.Create(new HP(100));
        watch.Snapshot(world);
        world.Remove<HP>(e);
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Exited)], watch.Handler.Changes);
    }

    [Fact]
    public void Removing_unrelated_component_keeps_membership()
    {
        using var world = new World();
        var watch = TrackHP(world);
        var e = world.Create(new HP(50), new Dead());
        watch.Snapshot(world);
        world.Remove<Dead>(e); // still has HP, so it still matches With<HP>
        watch.Diff(world);

        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Create_with_both_required_components_enters()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().With<HP>().With<Enemy>());
        watch.Snapshot(world);
        var e = world.Create(new HP(100), new Enemy());
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void Create_missing_a_required_component_is_not_reported()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().With<HP>().With<Enemy>());
        watch.Snapshot(world);
        world.Create(new HP(100)); // missing Enemy
        watch.Diff(world);

        Assert.Empty(watch.Handler.Changes);
    }

    [Fact]
    public void Add_of_second_required_component_enters()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().With<HP>().With<Enemy>());
        var e = world.Create(new HP(100));
        watch.Snapshot(world);
        world.Add(e, new Enemy()); // now has HP+Enemy
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void Only_matching_creates_enter()
    {
        using var world = new World();
        var watch = TrackHP(world);
        watch.Snapshot(world);

        var e1 = world.Create(new HP(10));
        var e2 = world.Create(new HP(20));
        world.CreateEmpty(); // no HP
        watch.Diff(world);

        Assert.Equal(2, watch.Handler.Changes.Count);
        Assert.Contains((e1, TransitionKind.Entered), watch.Handler.Changes);
        Assert.Contains((e2, TransitionKind.Entered), watch.Handler.Changes);
    }

    [Fact]
    public void Without_filter_enters_when_excluded_component_removed()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().With<HP>().Without<Dead>());
        var e = world.Create(new HP(100), new Dead());
        watch.Snapshot(world);
        world.Remove<Dead>(e); // now matches {HP, !Dead}
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void Without_filter_exits_when_excluded_component_added()
    {
        using var world = new World();
        var watch = Track(world, new QueryDescription().With<HP>().Without<Dead>());
        var e = world.Create(new HP(100));
        watch.Snapshot(world);
        world.Add(e, new Dead()); // no longer matches {HP, !Dead}
        watch.Diff(world);

        Assert.Equal([(e, TransitionKind.Exited)], watch.Handler.Changes);
    }

    // ── Enter / exit through Replay ─────────────────────────────────

    [Fact]
    public void Replay_create_produces_entered_transition()
    {
        var hostA = new World();
        var cs = new CommandStream(hostA);
        var e = cs.Create();
        cs.Add(e, new Position(1, 1));
        var delta = cs.Snapshot();

        var hostB = new World();
        var watch = Track(hostB, new QueryDescription().With<Position>());
        watch.Snapshot(hostB);

        new CommandStream(hostB).Replay(delta);

        watch.Diff(hostB);
        Assert.Contains(watch.Handler.Changes, t => t.Item2 == TransitionKind.Entered);
    }

    [Fact]
    public void Replay_destroy_produces_exited_transition()
    {
        var hostA = new World();
        var eA = hostA.Create(new Position(1, 1));
        var cs = new CommandStream(hostA);
        cs.Destroy(eA);
        var delta = cs.Snapshot();

        var hostB = new World();
        var eB = hostB.Create(new Position(1, 1));
        var watch = Track(hostB, new QueryDescription().With<Position>());
        watch.Snapshot(hostB);

        new CommandStream(hostB).Replay(delta);

        watch.Diff(hostB);
        Assert.Contains((eB, TransitionKind.Exited), watch.Handler.Changes);
    }

    [Fact]
    public void Replay_add_produces_entered_transition()
    {
        var hostA = new World();
        var eA = hostA.Create(new Position(0, 0));
        var cs = new CommandStream(hostA);
        cs.Add(eA, new Velocity(1, 1));
        var delta = cs.Snapshot();

        var hostB = new World();
        var eB = hostB.Create(new Position(0, 0));
        var watch = Track(hostB, new QueryDescription().With<Velocity>());
        watch.Snapshot(hostB);

        new CommandStream(hostB).Replay(delta);

        watch.Diff(hostB);
        Assert.Contains((eB, TransitionKind.Entered), watch.Handler.Changes);
    }

    // ── Baseline lifecycle ──────────────────────────────────────────

    [Fact]
    public void Remove_and_readd_produces_exit_then_enter_across_snapshots()
    {
        using var world = new World();
        var watch = TrackHP(world);
        var e = world.Create(new HP(100));

        watch.Snapshot(world);
        world.Remove<HP>(e);
        watch.Diff(world);
        Assert.Equal([(e, TransitionKind.Exited)], watch.Handler.Changes);

        watch.Handler = new TransitionRecorder(0);
        watch.Snapshot(world);
        world.Add(e, new HP(200));
        watch.Diff(world);
        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void TransitionWatch_new_Snapshot_and_Diff_forget_previous_members()
    {
        using var world = new World();
        var watch = world.Watch<TransitionRecorder>(new QueryDescription().With<Position>());
        var e = world.Create(new Position(0, 0));

        // A new Snapshot forgets a member that left before it.
        watch.Snapshot(world);
        world.Remove<Position>(e);
        watch.Snapshot(world);
        world.Add(e, new Position(0, 0));
        watch.Handler = new TransitionRecorder(0);
        watch.Diff(world);
        Assert.Equal([(e, TransitionKind.Entered)], watch.Handler.Changes);

        // A later Diff forgets a member the previous Diff saw.
        watch.Snapshot(world);
        watch.Handler = new TransitionRecorder(0);
        watch.Diff(world);
        Assert.Empty(watch.Handler.Changes);
        world.Remove<Position>(e);
        watch.Diff(world);
        Assert.Equal([(e, TransitionKind.Exited)], watch.Handler.Changes);
    }

    [Fact]
    public void BUG_TransitionWatch_recycled_entity_reports_exit_and_enter()
    {
        using var world = new World(entityCapacity: 1);
        var watch = Track(world, new QueryDescription().With<Position>());
        var e1 = world.Create(new Position(0, 0));
        watch.Snapshot(world);
        world.Destroy(e1);
        var e2 = world.Create(new Position(100, 100));
        watch.Diff(world);

        Assert.Equal([(e1, TransitionKind.Exited), (e2, TransitionKind.Entered)], watch.Handler.Changes);
    }

    [Fact]
    public void Multiple_Watch_instances_are_independent()
    {
        using var world = new World();
        var watch1 = TrackHP(world);
        var watch2 = TrackHP(world);
        watch1.Snapshot(world);
        watch2.Snapshot(world);
        var e = world.Create(new HP(100));

        watch1.Diff(world);
        Assert.Equal([(e, TransitionKind.Entered)], watch1.Handler.Changes);
        Assert.Empty(watch2.Handler.Changes); // watch2 has not diffed yet

        watch2.Diff(world);
        Assert.Equal([(e, TransitionKind.Entered)], watch2.Handler.Changes);
    }

    [Fact]
    public void BUG_TransitionWatch_reentrant_Diff_throws_and_recovers()
    {
        using var world = new World();
        var state = new ReentrantTransitionState();
        var watch = world.Watch<ReentrantTransitionHandler>(new QueryDescription().With<Position>());
        watch.Handler = new ReentrantTransitionHandler(state);
        state.Watch = watch;
        watch.Snapshot(world);
        world.Create(new Position(0, 0));

        Assert.Throws<InvalidOperationException>(() => watch.Diff(world));

        watch.Diff(world);
        Assert.Equal(2, state.CallCount);
    }

    // ── Guards ──────────────────────────────────────────────────────

    [Fact]
    public void Diff_before_Snapshot_throws()
    {
        using var world = new World();
        var watch = TrackHP(world);
        Assert.Throws<InvalidOperationException>(() => watch.Diff(world));
    }

    [Fact]
    public void Diff_null_before_Snapshot_throws_ArgumentNullException()
    {
        using var world = new World();
        var watch = TrackHP(world);
        Assert.Throws<ArgumentNullException>(() => watch.Diff(null!));
    }

    [Fact]
    public void Diff_after_world_dispose_throws()
    {
        var world = new World();
        var watch = TrackHP(world);
        watch.Snapshot(world);
        world.Dispose();

        Assert.Throws<ObjectDisposedException>(() => watch.Diff(world));
    }

    // ── Allocation: after warmup, steady state allocates nothing ────

    [Fact]
    public void TransitionWatch_allocates_zero_per_iteration_after_warmup()
    {
        const int entityCount = 100;
        const int warmup = 50;
        const int iterations = 100;

        using var world = new World();
        for (var i = 0; i < entityCount; i++)
            world.Create(new Position(0, 0));

        var watch = Track(world, new QueryDescription().With<Position>());

        for (var w = 0; w < warmup; w++)
        {
            watch.Snapshot(world);
            watch.Diff(world);
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            watch.Snapshot(world);
            watch.Diff(world);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        // Allow tiny framework noise; 0 is expected (WatchApi.Perf verifies steady state).
        Assert.True(allocated <= 32,
            $"Expected ≤32 B allocated after warmup, got {allocated} B over {iterations} iterations");
    }
}
