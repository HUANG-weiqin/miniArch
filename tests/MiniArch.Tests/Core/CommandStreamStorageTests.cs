using MiniArch.Core;

namespace MiniArchTests.Core;

public sealed class CommandStreamStorageTests
{
    private readonly record struct A(int Value);
    private readonly record struct B(long Value);
    private readonly record struct C(byte Value);
    private readonly record struct D(int Value);
    private readonly record struct Ref(Entity Value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interleaved_ranges_stay_editable_after_growth_clone_and_snapshot(bool deferred)
    {
        using var source = new World();
        using var replica = new World();
        var stream = new CommandStream(source, deferred);
        var entities = new Entity[257];
        var slots = new EntitySlot[entities.Length];
        for (var i = 0; i < entities.Length; i++)
        {
            var e = entities[i] = stream.Create();
            slots[i] = stream.Track(e);
            stream.Add(e, new B(i));
        }
        // Record by column. A non-tail range must grow without overwriting
        // its neighbours, including while copying an earlier pending entity.
        for (var i = 0; i < entities.Length; i++) stream.Add(entities[i], new A(i));
        foreach (var e in entities) stream.Add(e, new C(17));
        foreach (var e in entities) stream.Add(e, new D(42));
        foreach (var e in entities) stream.Add(e, new Ref(entities[0]));
        var copy = stream.Track(stream.Clone(entities[1]));
        var before = stream.Snapshot();
        for (var i = 0; i < entities.Length; i++)
        {
            var e = entities[i];
            stream.Remove<A>(e);
            stream.Set(e, new B(i + 1000));
            if ((i & 1) == 0) stream.Add(e, new A(-i));
        }
        stream.Validate();
        var delta = stream.Snapshot();
        Assert.False(before.AsSpan().SequenceEqual(delta.AsSpan()));
        Assert.True(stream.Submit());
        new CommandStream(replica).Replay(delta);
        Assert.Equal(source.Checksum(), replica.Checksum());
        Assert.Equal(source.CanonicalChecksum(), replica.CanonicalChecksum());
        Assert.Equal(new A(1), source.Get<A>(copy.Value));
        Assert.Equal(new B(1), source.Get<B>(copy.Value));
        for (var i = 0; i < slots.Length; i++)
        {
            var e = slots[i].Value;
            Assert.Equal(new Ref(slots[0].Value), source.Get<Ref>(e));
            Assert.Equal(new B(i + 1000), source.Get<B>(e));
            Assert.Equal(new C(17), source.Get<C>(e));
            Assert.Equal(new D(42), source.Get<D>(e));
            if ((i & 1) == 0) Assert.Equal(new A(-i), source.Get<A>(e));
            else Assert.False(source.Has<A>(e));
        }
    }

    [Fact]
    public void BUG_invalid_negative_id_cannot_alias_a_live_placeholder_by_sequence()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        var slot = stream.Track(stream.Create());
        var invalid = new Entity(-2, slot.Value.Version);
        stream.Add(slot.Value, new A(42));
        stream.Set(invalid, new A(99));
        stream.Submit();
        Assert.Equal(new A(42), world.Get<A>(slot.Value));

        stream.Create();
        stream.Destroy(invalid);
        Assert.Throws<InvalidOperationException>(() => stream.Snapshot());
        Assert.Throws<InvalidOperationException>(() => stream.Submit());
        Assert.Equal(1, world.EntityCount);
    }

    [Fact]
    public void A_pending_create_cannot_revive_an_earlier_stale_set()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        stream.Set(new Entity(0, 1), new A(99));
        var slot = stream.Track(stream.Create());
        stream.Add(slot.Value, new A(42));
        Assert.True(stream.Submit());
        Assert.Equal(new Entity(0, 1), slot.Value);
        Assert.Equal(new A(42), world.Get<A>(slot.Value));
    }

    [Fact]
    public void All_stale_submit_does_not_consume_a_saved_replay_registration()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        var slot = stream.Track(stream.Create());
        var delta = stream.Snapshot();
        stream.Clear();
        stream.Set(new Entity(0, 1), new A(1));
        Assert.False(stream.Submit());
        stream.Replay(delta, resolveSlots: true);
        Assert.True(world.IsAlive(slot.Value));
        Assert.False(stream.Submit());
    }

    [Fact]
    public void Set_reload_after_add_grows_the_destination_column()
    {
        using var world = new World(initialArchetypeCapacity: 4);
        var target = world.Create(new A(0));
        var stream = new CommandStream(world);
        stream.Set(target, new A(1));
        for (var i = 0; i < 128; i++) stream.Add(world.CreateEmpty(), new A(i));
        stream.Set(target, new A(999));
        stream.Validate();
        Assert.True(stream.Submit());
        Assert.Equal(new A(999), world.Get<A>(target));
    }

    [Fact]
    public void Repeated_clone_preserves_overlay_order_across_append_prune_and_clear()
    {
        using var world = new World();
        var stream = new CommandStream(world);
        var stale = world.Create(new A(0));
        var source = world.Create(new A(-1));
        for (var i = 0; i < 80; i++)
        {
            stream.Set(stale, new A(-i));
            stream.Set(source, new A(i));
        }
        var copies = new Entity[20];
        for (var i = 0; i < copies.Length; i++)
        {
            if (i == 12)
            {
                world.Destroy(stale);
                stream.Validate(); // compacts away half of the indexed commands
            }
            stream.Remove<A>(source);
            stream.Add(source, new A(i));
            copies[i] = stream.Clone(source);
        }
        Assert.True(stream.Submit());
        for (var i = 0; i < copies.Length; i++) Assert.Equal(new A(i), world.Get<A>(copies[i]));
        for (var i = 0; i < 64; i++) stream.Set(source, new A(500 + i));
        for (var i = 0; i < copies.Length; i++) copies[i] = stream.Clone(source);
        Assert.True(stream.Submit());
        foreach (var e in copies) Assert.Equal(new A(563), world.Get<A>(e));
    }

    [Fact]
    public void Clone_checks_the_latest_destroy_prefix_by_full_handle_and_resets_on_clear()
    {
        using var world = new World();
        var stream = new CommandStream(world);
        var source = world.Create(new A(42));
        for (var i = 0; i < 64; i++) stream.Destroy(new Entity(source.Id, source.Version + i + 1));
        stream.Clone(source);
        stream.Destroy(source);
        Assert.Throws<InvalidOperationException>(() => stream.Clone(source));
        stream.Clear();
        for (var i = 0; i < 64; i++) stream.Destroy(new Entity(source.Id, source.Version + i + 1));
        var clone = stream.Clone(source);
        Assert.True(stream.Submit());
        Assert.Equal(new A(42), world.Get<A>(clone));
    }
}
