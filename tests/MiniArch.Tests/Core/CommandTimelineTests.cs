using MiniArch.Core;

namespace MiniArchTests.Core;

public sealed class CommandTimelineTests
{
    private readonly record struct Position(int Value);

    public enum ConsumeMode
    {
        Submit,
        Snapshot,
        SnapshotInto
    }

    [Fact]
    public void BUG_Capture_rejects_outstanding_reservations_without_recycling_an_existing_snapshot()
    {
        using var world = new World();
        using var checkpoint = world.CaptureState();
        var stream = new CommandStream(world);
        var reserved = stream.Create();

        Assert.Throws<InvalidOperationException>(() => world.CaptureState());
        Assert.False(checkpoint.IsRecycled);

        stream.Destroy(reserved);
        using var afterCancellation = world.CaptureState();
        Assert.False(afterCancellation.IsRecycled);
        stream.Clear();
        world.RestoreState(checkpoint);
        Assert.True(checkpoint.IsRecycled);
        using var next = world.CaptureState();
        Assert.False(next.IsRecycled);
    }

    [Theory]
    [InlineData(ConsumeMode.Submit)]
    [InlineData(ConsumeMode.Snapshot)]
    [InlineData(ConsumeMode.SnapshotInto)]
    public void BUG_Pure_set_frame_is_rejected_after_restore_at_every_consume_entry(ConsumeMode mode)
    {
        using var world = new World();
        var entity = world.Create(new Position(1));
        var stream = new CommandStream(world);
        stream.Set(entity, new Position(2));
        using var checkpoint = world.CaptureState();
        world.RestoreState(checkpoint);

        var target = new FrameDelta();
        target.AddDestroy(new Entity(42, 1));
        var targetBefore = target.AsSpan().ToArray();
        void Consume()
        {
            switch (mode)
            {
                case ConsumeMode.Submit: _ = stream.Submit(); break;
                case ConsumeMode.Snapshot: _ = stream.Snapshot(); break;
                case ConsumeMode.SnapshotInto: stream.SnapshotInto(target); break;
            }
        }

        Assert.Throws<InvalidOperationException>(Consume);
        Assert.Throws<InvalidOperationException>(() => stream.Validate());
        Assert.Throws<InvalidOperationException>(() => stream.Clone(entity));
        Assert.Equal(new Position(1), world.Get<Position>(entity));
        Assert.Equal(targetBefore, target.AsSpan().ToArray());

        stream.Clear();
        stream.Set(entity, new Position(3));
        Assert.True(stream.Submit());
        Assert.Equal(new Position(3), world.Get<Position>(entity));
    }

    [Fact]
    public void Deferred_draft_can_be_captured_but_not_consumed_after_restore()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        stream.Create();
        using var checkpoint = world.CaptureState();
        world.RestoreState(checkpoint);

        Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        stream.Clear();
        var current = stream.Create();
        Assert.True(current.IsPlaceholder);
        Assert.True(stream.Submit());
        Assert.Equal(1, world.EntityCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BUG_Stale_clear_cannot_release_another_streams_identical_reservation(bool canceled)
    {
        using var world = new World();
        using var checkpoint = world.CaptureState();
        var stale = new CommandStream(world);
        var old = stale.Create();
        if (canceled)
            stale.Destroy(old);

        world.RestoreState(checkpoint);
        var current = new CommandStream(world);
        var fresh = current.Create();
        Assert.Equal(old, fresh);
        Assert.Throws<InvalidOperationException>(() => stale.Create());
        if (!canceled)
            Assert.Throws<InvalidOperationException>(() => stale.Destroy(fresh));
        Assert.Throws<InvalidOperationException>(() => stale.Submit());

        stale.Clear();
        Assert.True(current.Submit());
        Assert.True(world.IsAlive(fresh));

        var rebound = stale.Create();
        Assert.True(stale.Submit());
        Assert.True(world.IsAlive(rebound));
    }

    [Fact]
    public void BUG_Placeholder_lookup_survives_another_deferred_streams_clear()
    {
        // Debug builds stamped each placeholder with a World-wide epoch that any
        // stream's Clear bumped, so after another stream cleared, this stream's
        // Add/Destroy on its own placeholders were silently dropped (Debug only).
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        var other = new CommandStream(world, deferredEntities: true);
        var a = stream.Create();
        var b = stream.Create();
        var c = stream.Create();
        var slotA = stream.Track(a);
        var slotC = stream.Track(c);

        other.Clear();
        stream.Add(a, new Position(1)); // not the last-created placeholder
        stream.Add(c, new Position(3)); // the last-created placeholder
        stream.Destroy(b);              // cancels a pending placeholder

        Assert.True(stream.Submit());
        Assert.Equal(2, world.EntityCount);
        Assert.Equal(new Position(1), world.Get<Position>(slotA.Value));
        Assert.Equal(new Position(3), world.Get<Position>(slotC.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BUG_Pending_slot_released_by_unvalidated_replay_stays_rejected_after_more_recording(bool cancelLater)
    {
        // An unvalidated delta with a bare Release, replayed through another
        // stream, frees this stream's pending slot. A later Create or cancel
        // used to resync the stream's release epoch, so Submit skipped its slot
        // check and materialized rows for entities that are not alive.
        using var world = new World();
        var stream = new CommandStream(world);
        var a = stream.Create();
        stream.Add(a, new Position(7));
        var bare = new FrameDelta();
        bare.AddRelease(a);
        new CommandStream(world).Replay(bare);

        var later = stream.Create();
        if (cancelLater)
            stream.Destroy(later);

        var ex = Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Contains("no longer in reserved state", ex.Message);
        Assert.Equal(0, world.EntityCount);
        Assert.Empty(MiniArch.Diagnostics.WorldValidator.Validate(world).Issues);
    }

    [Fact]
    public void Empty_and_failed_recording_do_not_bind_a_stream_to_an_old_timeline()
    {
        using var world = new World();
        using var checkpoint = world.CaptureState();
        var stream = new CommandStream(world);
        Assert.Throws<InvalidOperationException>(() => stream.Clone(new Entity(99, 0)));

        world.RestoreState(checkpoint);
        var entity = world.Create(new Position(1));
        stream.Set(entity, new Position(2));
        Assert.True(stream.Submit());
        Assert.Equal(new Position(2), world.Get<Position>(entity));
    }

    [Fact]
    public void A_frame_pruned_to_empty_can_record_after_restore()
    {
        using var world = new World();
        var entity = world.Create(new Position(1));
        using var checkpoint = world.CaptureState();
        var stream = new CommandStream(world);
        stream.Set(entity, new Position(2));
        world.Destroy(entity);
        Assert.False(stream.Submit());

        world.RestoreState(checkpoint);
        stream.Set(entity, new Position(3));
        Assert.True(stream.Submit());
        Assert.Equal(new Position(3), world.Get<Position>(entity));
    }

    [Fact]
    public void Snapshot_clear_and_own_replay_can_resolve_slots_after_restore()
    {
        using var world = new World();
        using var checkpoint = world.CaptureState();
        var stream = new CommandStream(world, deferredEntities: true);
        var placeholder = stream.Create();
        var slot = stream.Track(placeholder);
        stream.Add(placeholder, new Position(7));
        var delta = stream.Snapshot();
        stream.Clear();

        world.RestoreState(checkpoint);
        stream.Replay(delta, resolveSlots: true);
        Assert.True(world.IsAlive(slot.Value));
        Assert.Equal(new Position(7), world.Get<Position>(slot.Value));
    }

    [Theory]
    [InlineData(ConsumeMode.Snapshot, false)]
    [InlineData(ConsumeMode.SnapshotInto, false)]
    [InlineData(ConsumeMode.Snapshot, true)]
    [InlineData(ConsumeMode.SnapshotInto, true)]
    public void Prepared_wire_and_typed_apply_preserve_cancelled_batch_parity(
        ConsumeMode mode, bool deferred)
    {
        using var source = new World();
        using var replica = new World();
        var sourceEntity = source.Create(new Position(1));
        var replicaEntity = replica.Create(new Position(1));
        Assert.Equal(sourceEntity, replicaEntity);
        var stream = new CommandStream(source, deferredEntities: deferred);
        var canceled = stream.Create();
        stream.Destroy(canceled);
        var live = stream.Create();
        stream.Add(live, new Position(2));
        stream.Set(sourceEntity, new Position(3));

        FrameDelta delta;
        switch (mode)
        {
            case ConsumeMode.Snapshot:
                delta = stream.Snapshot();
                Assert.True(stream.Submit());
                break;
            case ConsumeMode.SnapshotInto:
                delta = new FrameDelta();
                stream.SnapshotInto(delta);
                Assert.True(stream.Submit());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }

        delta.Validate();
        new CommandStream(replica).Replay(delta);
        Assert.Equal(source.CanonicalChecksum(), replica.CanonicalChecksum());
        Assert.Equal(source.CreateEmpty(), replica.CreateEmpty());
    }
}
