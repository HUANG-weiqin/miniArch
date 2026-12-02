using MiniArch;
using MiniArch.Core;
using MiniArch.Tests.Core.TestSupport;

namespace MiniArchTests.Core;

/// <summary>
/// Hostile-wire / attack-surface tests for FrameDelta replay.
///
/// Design: <see cref="FrameDelta.Validate()"/> is the wire-structure defense
/// boundary: it walks the delta once and rejects structural violations with
/// clear errors. Target-World allocator compatibility remains a separate replay
/// precondition and is not made transactional by validation.
///
/// These tests document:
///   A) <c>delta.Validate()</c> → throws (malformed delta rejected)
///   B) <c>new CommandStream(world).Replay(delta)</c> without prior Validate → silently corrupts
///      (demonstrating WHY validation is needed for untrusted deltas)
///
/// The first block of each test shows the safe path (A).  The second block (B)
/// documents the current unfixed behavior —present so that the gap is visible
/// and any future fix that changes (B) is immediately caught.
/// </summary>
public sealed class FrameDeltaAttackSurfaceTests
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Health(int Value);
    private readonly record struct Linked(Entity Target);

    // ── helpers ──────────────────────────────────────────────────────────

    private static byte[] V(int value)
    {
        var bytes = new System.Collections.Generic.List<byte>();
        uint v = (uint)value;
        do
        {
            var b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            bytes.Add(b);
        } while (v != 0);
        return bytes.ToArray();
    }

    private static byte[] Enc(Entity e) => [.. V(e.Id == -1 ? 0 : e.Id + 1), .. V(e.Version)];

    private static int QueryCount(World w)
    {
        var count = 0;
        foreach (var chunk in w.Query(new QueryDescription()).GetChunks())
            count += chunk.Count;
        return count;
    }

    // ══════════════════════════════════════════════════════════
    //  1. Create-without-Reserve
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_create_without_reserve()
    {
        var delta = TestDelta.FromWire([0x03, 0x01, 0x01, 0x00]);

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("without preceding Reserve", ex.Message);
    }

    [Fact]
    public void Replay_without_validate_accepts_create_without_reserve_and_leaks_ghost()
    {
        var delta = TestDelta.FromWire([0x03, 0x01, 0x01, 0x00]);
        var world = new World();

        new CommandStream(world).Replay(delta); // no Validate → ghost created

        Assert.Equal(1, QueryCount(world));
        Assert.Equal(0, world.EntityCount);
        Assert.False(world.IsAlive(new Entity(0, 1)));
    }

    // ══════════════════════════════════════════════════════════
    //  2. Duplicate Create
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_duplicate_create()
    {
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(new Entity(0, 1)), 0x00]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(new Entity(0, 1)), 0x00]);
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("without preceding Reserve", ex.Message);
    }

    [Fact]
    public void Replay_without_validate_accepts_duplicate_create_and_leaks_row()
    {
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(new Entity(0, 1)), 0x00]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(new Entity(0, 1)), 0x00]);
        var delta = TestDelta.FromWire(buf.ToArray());
        var world = new World();

        new CommandStream(world).Replay(delta); // no Validate → duplicate row leaked

        Assert.Equal(2, QueryCount(world));
        Assert.Equal(1, world.EntityCount);
    }

    // ══════════════════════════════════════════════════════════
    //  3. Reserve mismatch — target allocator compatibility (not delta validation)
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_does_not_check_allocator_state_so_reserve_mismatch_still_replay_rejects()
    {
        // Validate() only checks delta structure, not world allocator state.
        // Replay owns that boundary and must reject incompatibility atomically.
        var entity = new Entity(5, 1);
        var delta = TestDelta.FromWire([
            (byte)DeltaOpKind.Reserve, .. Enc(entity),
            (byte)DeltaOpKind.Create, .. Enc(entity), 0x00]);
        delta.Validate(); // passes —delta structure is fine

        var world = new World();
        world.CreateEmpty();
        var ex = Assert.Throws<InvalidOperationException>(() => new CommandStream(world).Replay(delta));
        Assert.Contains("out of sync", ex.Message);
        Assert.Equal(new Entity(1, 1), world.CreateEmpty());
    }

    // ══════════════════════════════════════════════════════════
    //  4. Component data size mismatch
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_component_data_size_mismatch()
    {
        var posType = Component<Position>.ComponentType.Value;
        // sizeof(Position) = 8, delta declares dataSize = 1
        var buf = new System.Collections.Generic.List<byte>();
        buf.Add((byte)DeltaOpKind.Set);
        buf.AddRange(Enc(new Entity(0, 1)));
        buf.AddRange(V(posType));
        buf.AddRange(V(1)); // wrong size
        buf.Add(0x42);

        var delta = new FrameDelta { _buffer = buf.ToArray(), _length = buf.Count, _opCount = 1 };

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("has size", ex.Message);
        Assert.Contains("but delta declares", ex.Message);
    }

    // Validate checks each (type, size) once per run of equal pairs; a pair that
    // differs in either part after a valid run is still checked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Validate_rejects_a_size_mismatch_after_valid_ops_of_another_pair(bool sameType)
    {
        var posType = Component<Position>.ComponentType.Value;
        var hpType = Component<Health>.ComponentType.Value;
        var buf = new System.Collections.Generic.List<byte>();
        for (var i = 0; i < 2; i++)
        {
            buf.Add((byte)DeltaOpKind.Set);
            buf.AddRange(Enc(new Entity(i, 1)));
            buf.AddRange(V(posType));
            buf.AddRange(V(8));
            buf.AddRange(new byte[8]);
        }
        buf.Add((byte)DeltaOpKind.Set);
        buf.AddRange(Enc(new Entity(2, 1)));
        buf.AddRange(V(sameType ? posType : hpType));
        buf.AddRange(V(sameType ? 4 : 8)); // Position is 8 bytes, Health 4
        buf.AddRange(new byte[sameType ? 4 : 8]);

        var delta = new FrameDelta { _buffer = buf.ToArray(), _length = buf.Count, _opCount = 3 };

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("but delta declares", ex.Message);
    }

    [Fact]
    public void Replay_without_validate_accepts_size_mismatch_and_corrupts_data()
    {
        // Buffer: [Set Entity(0,1) type=Position size=1] [0x42]
        //         [Destroy Entity(127,1)] [padding for 8-byte read]
        // WriteComponentRaw copies 8 bytes regardless of declared size=1,
        // reading the Destroy op's bytes as component data.
        var world = new World();
        var e = world.CreateEmpty();
        world.Add(e, new Position(100, 200));

        var posType = Component<Position>.ComponentType.Value;
        var buf = new System.Collections.Generic.List<byte>();
        buf.Add((byte)DeltaOpKind.Set);
        buf.AddRange(Enc(new Entity(0, 1)));
        buf.AddRange(V(posType));
        buf.AddRange(V(1)); // dataSize on wire = 1 (wrong; sizeof = 8)
        buf.Add(0x42);
        buf.Add((byte)DeltaOpKind.Destroy);
        buf.AddRange(Enc(new Entity(127, 1)));
        buf.Add((byte)DeltaOpKind.Destroy);
        buf.AddRange(Enc(new Entity(255, 1)));

        var delta = new FrameDelta { _buffer = buf.ToArray(), _length = buf.Count, _opCount = 3 };

        new CommandStream(world).Replay(delta); // no Validate → silent corruption

        Assert.True(world.TryGet(e, out Position p));
        Assert.NotEqual(100, p.X);
        Assert.NotEqual(200, p.Y);
    }

    // A size mismatch is accepted corruption only while the component's bytes
    // stay inside the delta. When the declared size is short and the component
    // runs past the delta's end, the copy would read past it: into stale bytes
    // of a reused buffer, or past the array of an exactly sized one. The bytes
    // beyond _length below stand in for both.
    private static FrameDelta WithStaleTail(System.Collections.Generic.List<byte> ops, int opCount)
    {
        var length = ops.Count;
        ops.AddRange(System.Linq.Enumerable.Repeat((byte)0xEE, 16));
        return new FrameDelta { _buffer = ops.ToArray(), _length = length, _opCount = opCount };
    }

    [Fact]
    public void BUG_replay_set_never_reads_component_bytes_past_the_delta_end()
    {
        var world = new World();
        var e = world.CreateEmpty();
        world.Add(e, new Position(100, 200));

        var buf = new System.Collections.Generic.List<byte> { (byte)DeltaOpKind.Set };
        buf.AddRange(Enc(e));
        buf.AddRange(V(Component<Position>.ComponentType.Value));
        buf.AddRange(V(1)); // declares 1 byte; Position is 8
        buf.Add(0x42);

        var ex = Assert.Throws<InvalidOperationException>(
            () => new CommandStream(world).Replay(WithStaleTail(buf, 1)));
        Assert.Contains("remain in the delta", ex.Message);
        Assert.True(world.TryGet(e, out Position p));
        Assert.Equal(new Position(100, 200), p);
    }

    [Fact]
    public void BUG_replay_add_never_reads_component_bytes_past_the_delta_end()
    {
        var world = new World();
        var e = world.Create(new Health(5));

        var buf = new System.Collections.Generic.List<byte> { (byte)DeltaOpKind.Add };
        buf.AddRange(Enc(e));
        buf.AddRange(V(Component<Position>.ComponentType.Value));
        buf.AddRange(V(1)); // declares 1 byte; Position is 8
        buf.Add(0x42);

        var ex = Assert.Throws<InvalidOperationException>(
            () => new CommandStream(world).Replay(WithStaleTail(buf, 1)));
        Assert.Contains("remain in the delta", ex.Message);
        Assert.False(world.Has<Position>(e));
    }

    [Fact]
    public void BUG_replay_create_never_reads_component_bytes_past_the_delta_end()
    {
        var world = new World();
        var e = new Entity(0, 1);

        var buf = new System.Collections.Generic.List<byte> { (byte)DeltaOpKind.Reserve };
        buf.AddRange(Enc(e));
        buf.Add((byte)DeltaOpKind.Create);
        buf.AddRange(Enc(e));
        buf.AddRange(V(1)); // one component
        buf.AddRange(V(Component<Position>.ComponentType.Value));
        buf.AddRange(V(1)); // declares 1 byte; Position is 8
        buf.Add(0x42);

        var ex = Assert.Throws<InvalidOperationException>(
            () => new CommandStream(world).Replay(WithStaleTail(buf, 2)));
        Assert.Contains("remain in the delta", ex.Message);
    }

    // ══════════════════════════════════════════════════════════
    //  5. Negative component count in Create
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_negative_component_count()
    {
        // Reserve(0,1) + Create(0,1) compCount=-1
        // Build delta manually so Deserialize does not eagerly reject it;
        // the purpose of this test is to verify Validate catches it.
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, 0x00, 0x01]);
        buf.AddRange([(byte)DeltaOpKind.Create, 0x00, 0x01]);
        buf.AddRange(V(-1)); // compCount = -1
        var delta = new FrameDelta { _buffer = buf.ToArray(), _length = buf.Count, _opCount = 2 };

        // ReadVarint rejects the unsigned LEB128 encoding of -1 (above int.MaxValue),
        // so no decoded count is ever negative.
        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("int.MaxValue", ex.Message);
    }

    // ══════════════════════════════════════════════════════════
    //  6. Duplicate component types in Create payload
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_duplicate_component_types_in_create()
    {
        var healthType = Component<Health>.ComponentType.Value;
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);
        buf.Add((byte)DeltaOpKind.Create);
        buf.AddRange(Enc(new Entity(0, 1)));
        buf.AddRange(V(2)); // compCount = 2
        buf.AddRange(V(healthType)); buf.AddRange(V(4)); buf.AddRange(System.BitConverter.GetBytes(1));
        buf.AddRange(V(healthType)); buf.AddRange(V(4)); buf.AddRange(System.BitConverter.GetBytes(100));

        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("Duplicate component type", ex.Message);
    }

    [Fact]
    public void Replay_without_validate_accepts_duplicate_types_last_write_wins()
    {
        var healthType = Component<Health>.ComponentType.Value;
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);
        buf.Add((byte)DeltaOpKind.Create);
        buf.AddRange(Enc(new Entity(0, 1)));
        buf.AddRange(V(2));
        buf.AddRange(V(healthType)); buf.AddRange(V(4)); buf.AddRange(System.BitConverter.GetBytes(1));
        buf.AddRange(V(healthType)); buf.AddRange(V(4)); buf.AddRange(System.BitConverter.GetBytes(100));

        var delta = TestDelta.FromWire(buf.ToArray());
        var world = new World();

        new CommandStream(world).Replay(delta); // no Validate → last write wins

        Assert.True(world.IsAlive(new Entity(0, 1)));
        Assert.True(world.TryGet(new Entity(0, 1), out Health h));
        Assert.Equal(100, h.Value);
    }

    // ══════════════════════════════════════════════════════════
    //  7. State machine: Reserve → Release → Create rejected
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_create_after_release()
    {
        // Reserve(0,1) → Release(0,1) → Create(0,1) should be rejected
        // because Create comes after the entity entered terminal state.
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);
        buf.AddRange([(byte)DeltaOpKind.Release, .. Enc(new Entity(0, 1))]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(new Entity(0, 1)), 0x00]);
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("without preceding Reserve", ex.Message);
    }

    [Fact]
    public void Validate_rejects_release_after_create()
    {
        // Reserve(0,1) → Create(0,1) → Release(0,1) should be rejected
        // because Release comes after entity is already created.
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(new Entity(0, 1)), 0x00]);
        buf.AddRange([(byte)DeltaOpKind.Release, .. Enc(new Entity(0, 1))]);
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("without preceding Reserve", ex.Message);
    }

    [Fact]
    public void Validate_rejects_release_without_reserve()
    {
        // Release(0,1) without Reserve
        var delta = TestDelta.FromWire([(byte)DeltaOpKind.Release, 0x00, 0x01]);

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("without preceding Reserve", ex.Message);
    }

    [Fact]
    public void BUG_Validate_rejects_unterminated_reservation()
    {
        var delta = TestDelta.FromWire([(byte)DeltaOpKind.Reserve, .. Enc(new Entity(0, 1))]);

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("terminal", ex.Message);
    }

    [Fact]
    public void BUG_Validate_rejects_placeholder_use_before_create()
    {
        var positionType = Component<Position>.ComponentType.Value;
        var placeholder = new Entity(-1, 0);
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(placeholder)]);
        buf.AddRange([(byte)DeltaOpKind.Add, .. Enc(placeholder)]);
        buf.AddRange(V(positionType));
        buf.AddRange(V(8));
        buf.AddRange(new byte[8]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(placeholder), 0x00]);
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("before Create", ex.Message);
    }

    [Theory]
    [InlineData((byte)DeltaOpKind.Add, false)]
    [InlineData((byte)DeltaOpKind.Set, false)]
    [InlineData((byte)DeltaOpKind.Remove, false)]
    [InlineData((byte)DeltaOpKind.Add, true)]
    [InlineData((byte)DeltaOpKind.Set, true)]
    [InlineData((byte)DeltaOpKind.Remove, true)]
    public void BUG_Validate_rejects_operations_after_destroy(byte followingOp, bool placeholder)
    {
        using var world = new World();
        var entity = placeholder ? new Entity(-1, 0) : world.Create(new Health(1));
        var healthType = Component<Health>.ComponentType.Value;
        var buf = new System.Collections.Generic.List<byte>();
        if (placeholder)
        {
            buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(entity)]);
            buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(entity), 0x00]);
        }
        buf.AddRange([(byte)DeltaOpKind.Destroy, .. Enc(entity)]);
        buf.AddRange([followingOp, .. Enc(entity)]);
        if (followingOp is (byte)DeltaOpKind.Add or (byte)DeltaOpKind.Set)
        {
            buf.AddRange(V(healthType));
            buf.AddRange(V(4));
            buf.AddRange(System.BitConverter.GetBytes(2));
        }
        else if (followingOp == (byte)DeltaOpKind.Remove)
            buf.AddRange(V(healthType));

        var delta = TestDelta.FromWire(buf.ToArray());
        var before = world.CanonicalChecksum();
        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("destroyed entity", ex.Message);
        Assert.Equal(before, world.CanonicalChecksum());
    }

    [Fact]
    public void Repeated_existing_destroy_is_idempotent_in_local_and_imported_deltas()
    {
        using var source = new World();
        using var replica = new World();
        var entity = source.Create(new Health(1));
        Assert.Equal(entity, replica.Create(new Health(1)));
        var stream = new CommandStream(source);
        stream.Destroy(entity);
        stream.Destroy(entity);
        var local = stream.Snapshot();
        Assert.Equal(2, local.OperationCount);
        local.Validate();
        var imported = TestDelta.FromWire(local.AsSpan());
        imported.Validate();

        stream.Replay(local);
        stream.Clear();
        new CommandStream(replica).Replay(imported);
        Assert.Equal(source.CanonicalChecksum(), replica.CanonicalChecksum());
        Assert.Equal(source.CreateEmpty(), replica.CreateEmpty());
    }

    [Fact]
    public void Validate_allows_operations_on_recycled_entity_with_new_version()
    {
        using var world = new World();
        var old = world.Create(new Health(1));
        var recycled = new Entity(old.Id, old.Version + 1);
        var healthType = Component<Health>.ComponentType.Value;
        var delta = TestDelta.FromWire([
            (byte)DeltaOpKind.Destroy, .. Enc(old),
            (byte)DeltaOpKind.Reserve, .. Enc(recycled),
            (byte)DeltaOpKind.Create, .. Enc(recycled), 0x00,
            (byte)DeltaOpKind.Add, .. Enc(recycled), .. V(healthType), .. V(4),
            .. System.BitConverter.GetBytes(2)]);

        delta.Validate();
        new CommandStream(world).Replay(delta);
        Assert.False(world.IsAlive(old));
        Assert.True(world.IsAlive(recycled));
        Assert.Equal(new Health(2), world.Get<Health>(recycled));
    }

    [Fact]
    public void BUG_Validate_rejects_unknown_remove_component_type()
    {
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Remove, .. Enc(new Entity(0, 1))]);
        buf.AddRange(V(int.MaxValue));
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("Unknown component type", ex.Message);
    }

    [Fact]
    public void BUG_Validate_rejects_unreserved_embedded_placeholder()
    {
        var owner = new Entity(-1, 0);
        var missingTarget = new Entity(-1, 1);
        var linkedType = Component<Linked>.ComponentType.Value;
        var payload = new Linked(missingTarget);
        var payloadBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(
            System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref payload, 1));

        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange([(byte)DeltaOpKind.Reserve, .. Enc(owner)]);
        buf.AddRange([(byte)DeltaOpKind.Create, .. Enc(owner), 0x01]);
        buf.AddRange(V(linkedType));
        buf.AddRange(V(payloadBytes.Length));
        buf.AddRange(payloadBytes.ToArray());
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("embedded placeholder", ex.Message);
    }

    // ══════════════════════════════════════════════════════════
    //  8. Placeholder entity shape + seq validation
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Validate_rejects_entity_id_less_than_negative_one()
    {
        // Entity(-2, 0): Id=-2 is neither a valid placeholder (must be -1)
        // nor a valid real entity (must be >= 0).
        // Wire: Reserve tag + id=-2 (unsigned LEB128: FE FF FF FF 0F) + ver=0
        // ReadVarint now rejects the negative encoding during Deserialize,
        // so deserialization itself throws before Validate is called.
        var wire = new byte[] {
            (byte)DeltaOpKind.Reserve,
            0xFE, 0xFF, 0xFF, 0xFF, 0x0F,  // id = -2 (unsigned LEB128 of -2 exceeds int.MaxValue)
            0x00                              // version = 0
        };
        var ex = Assert.Throws<InvalidOperationException>(() => TestDelta.FromWire(wire));
        Assert.Contains("int.MaxValue", ex.Message);
    }

    [Fact]
    public void Validate_rejects_placeholder_seq_exceeding_max()
    {
        // Entity(-1, MaxPlaceholderSeq + 1) should be rejected.
        var hugeSeq = FrameDelta.MaxPlaceholderSeq + 1;
        var buf = new System.Collections.Generic.List<byte>();
        buf.Add((byte)DeltaOpKind.Reserve);
        buf.AddRange(V(0));  // placeholder id: bias -1 → 0
        buf.AddRange(V(hugeSeq));
        var delta = TestDelta.FromWire(buf.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("exceeds max", ex.Message);
    }

    [Fact]
    public void BUG_Validate_rejects_zero_version_real_entity()
    {
        var delta = TestDelta.FromWire([(byte)DeltaOpKind.Destroy, .. Enc(new Entity(0, 0))]);

        var ex = Assert.Throws<InvalidOperationException>(() => delta.Validate());
        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ══════════════════════════════════════════════════════════
    //  9. Replay never pre-grows storage from wire entity ids
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Replay_destroy_with_huge_entity_id_is_a_noop()
    {
        // Wire: Destroy(100_000_000, 1) — id = 100M, version = 1.
        var id = 100_000_000;
        var buf = new System.Collections.Generic.List<byte>();
        buf.Add((byte)DeltaOpKind.Destroy);
        buf.AddRange(V(id));
        buf.AddRange(V(1));
        var delta = TestDelta.FromWire(buf.ToArray());

        // Must not allocate storage for the wire id.
        var world = new World();
        new CommandStream(world).Replay(delta);

        // Destroy on non-existent entity is a no-op.
        Assert.Equal(0, world.EntityCount);
    }

    // ══════════════════════════════════════════════════════════
    //  10. Decoder negative length/size/count rejection
    // ══════════════════════════════════════════════════════════

    [Fact]
    public void Decoder_ReadBytes_negative_length_throws()
    {
        var buf = new byte[64];
        var decoder = new FrameDelta.OpDecoder(buf, buf.Length);
        // A negative length is larger than any remaining span as unsigned.
        var ex = Assert.Throws<InvalidOperationException>(() => decoder.ReadBytes(-1));
        Assert.Contains("insufficient data bytes", ex.Message);
    }

    [Fact]
    public void Decoder_SkipData_negative_size_throws()
    {
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange(V(1234)); // component type id
        buf.AddRange(V(-1));   // size = -1
        var decoder = new FrameDelta.OpDecoder(buf.ToArray(), buf.Count);
        // ReadVarint rejects the unsigned LEB128 encoding of -1.
        var ex = Assert.Throws<InvalidOperationException>(() => decoder.SkipData());
        Assert.Contains("int.MaxValue", ex.Message);
    }

    [Fact]
    public void Decoder_SkipCreatePayload_negative_count_throws()
    {
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange(V(-1)); // compCount = -1
        var decoder = new FrameDelta.OpDecoder(buf.ToArray(), buf.Count);
        // ReadVarint rejects the unsigned LEB128 encoding of -1.
        var ex = Assert.Throws<InvalidOperationException>(() => decoder.SkipCreatePayload());
        Assert.Contains("int.MaxValue", ex.Message);
    }

    [Fact]
    public void Decoder_SkipCreatePayload_negative_component_size_throws()
    {
        var buf = new System.Collections.Generic.List<byte>();
        buf.AddRange(V(1));   // compCount = 1
        buf.AddRange(V(42));  // component type
        buf.AddRange(V(-1));  // size = -1 (unsigned LEB128 exceeds int.MaxValue)
        var decoder = new FrameDelta.OpDecoder(buf.ToArray(), buf.Count);
        // ReadVarint rejects the unsigned LEB128 encoding of -1.
        var ex = Assert.Throws<InvalidOperationException>(() => decoder.SkipCreatePayload());
        Assert.Contains("int.MaxValue", ex.Message);
    }

    // ══════════════════════════════════════════════════════════
    //  11. Int-adder overflow — large positive size/length bypasses bounds check
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// When <c>_pos &gt; 0</c> and <c>size = int.MaxValue</c>, the check
    /// <c>_pos + size &gt; _end</c> overflows to negative and passes.
    /// The decoder must reject with <see cref="InvalidOperationException"/>.
    /// </summary>
    [Fact]
    public void Decoder_ReadBytes_overflow_length_throws()
    {
        // _pos = 5, _end = 10 → only 5 bytes remaining
        // length = int.MaxValue → 5 + int.MaxValue overflows in old code
        var buf = new byte[10];
        var decoder = new FrameDelta.OpDecoder(buf, buf.Length);
        decoder.ReadBytes(5); // advance _pos to 5
        Assert.Throws<InvalidOperationException>(() => decoder.ReadBytes(int.MaxValue));
    }

    [Fact]
    public void Decoder_SkipData_overflow_size_throws()
    {
        // Wire: small component type (0x00) + size = int.MaxValue (FF FF FF FF 07)
        // After reading type (+1) and size (+5), _pos = 6, _end = 6.
        // _pos + int.MaxValue overflows → old code bypasses bounds.
        var buf = new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0x07 };
        var decoder = new FrameDelta.OpDecoder(buf, buf.Length);

        Assert.Throws<InvalidOperationException>(() =>
        {
            decoder.SkipData();
            // If SkipData didn't throw (old code: overflow bypass),
            // attempting the next read will crash with IndexOutOfRangeException.
            decoder.MoveNext();
        });
    }

    [Fact]
    public void Decoder_SkipCreatePayload_overflow_component_size_throws()
    {
        // Wire: compCount=1, type=42, size=int.MaxValue (FF FF FF FF 07)
        // After reading count (+1), type (+1), size (+5): _pos=7, _end=7.
        var buf = new byte[] { 0x01, 0x2A, 0xFF, 0xFF, 0xFF, 0xFF, 0x07 };
        var decoder = new FrameDelta.OpDecoder(buf, buf.Length);

        Assert.Throws<InvalidOperationException>(() =>
        {
            decoder.SkipCreatePayload();
            decoder.MoveNext();
        });
    }

    /// <summary>
    /// Reproduces the reviewer's exact malformed wire bytes:
    /// Set op (0x06) + Entity(0,0) + component size = int.MaxValue.
    /// Before fix: _pos + size overflows, bypasses bounds check, then
    /// next MoveNext throws IndexOutOfRangeException (uncontrolled).
    /// After fix: must throw <see cref="InvalidOperationException"/>.
    /// </summary>
    [Fact]
    public void Deserialize_rejects_overflow_size_with_invalid_operation()
    {
        // 0x06 = Set, 0x00 = entity id, 0x00 = entity ver,
        // 0x00 = component type, 0xFF,0xFF,0xFF,0xFF,0x07 = size = int.MaxValue
        var wire = new byte[] { 0x06, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0x07 };

        var ex = Record.Exception(() => TestDelta.FromWire(wire));
        Assert.IsType<InvalidOperationException>(ex);
    }

    // A Set caches its archetype's column base. A Remove that moves rows into
    // that archetype can reallocate its storage, so the Set after it must
    // write to the current storage, not through the old base.
    [Fact]
    public void Replay_set_after_archetype_growth_writes_to_current_storage()
    {
        var world = new World();
        var target = world.Create(new Position(0, 0));
        var holders = new Entity[2000];
        for (var i = 0; i < holders.Length; i++)
            holders[i] = world.Create(new Position(-1, -1), new Health(i));

        var posType = Component<Position>.ComponentType.Value;
        var healthType = Component<Health>.ComponentType.Value;
        var buf = new System.Collections.Generic.List<byte>();
        void SetPos(Entity e, int x)
        {
            buf.Add((byte)DeltaOpKind.Set);
            buf.AddRange(Enc(e));
            buf.AddRange(V(posType));
            buf.AddRange(V(8));
            buf.AddRange(System.BitConverter.GetBytes(x));
            buf.AddRange(System.BitConverter.GetBytes(0));
        }

        SetPos(target, 1);
        for (var i = 0; i < holders.Length; i++)
        {
            buf.Add((byte)DeltaOpKind.Remove); // moves the holder into target's archetype
            buf.AddRange(Enc(holders[i]));
            buf.AddRange(V(healthType));
            SetPos(target, i + 2); // a different value each time, so a lost write shows
        }

        var delta = new FrameDelta { _buffer = buf.ToArray(), _length = buf.Count, _opCount = buf.Count };
        // Premise: the holders must move into target's own archetype, or the
        // growth they cause never touches the storage target's Set writes to.
        world.TryGetLocation(target, out var targetLocation);
        world.TryGetLocation(holders[0], out var holderLocation);
        var removeDestination = world.GetOrCreateArchetype(
            holderLocation.Archetype!.Signature.Remove(Component<Health>.ComponentType));
        Assert.Same(targetLocation.Archetype, removeDestination);

        new CommandStream(world).Replay(delta);

        Assert.False(world.Has<Health>(holders[0])); // the Remove really ran
        Assert.True(world.TryGet(target, out Position p));
        Assert.Equal(new Position(holders.Length + 1, 0), p);
    }
}
