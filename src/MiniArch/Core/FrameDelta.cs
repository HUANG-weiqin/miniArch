using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniArch.Core;

/// <summary>
/// Stores a sequence of world operations in a compact self-contained byte buffer.
/// Operations are stored in temporal order, making the delta suitable for
/// deterministic replay and zero-copy serialization.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two entity-id modes:</b> a <c>FrameDelta</c> can carry either
/// <b>placeholder</b> entities (<c>Entity(-1, seq)</c>) or <b>real</b>
/// entities. The wire format is identical: entity Id is encoded with a
/// +1 bias (placeholder -1 → 0, real n → n+1), Version as a standard
/// unsigned LEB128 varint, so the consumer must know which mode to
/// expect.
/// </para>
/// <list type="bullet">
/// <item>
/// <b>Placeholder delta</b> (multi-host lockstep): produced by
/// <see cref="CommandStream.Snapshot"/> on a stream constructed with
/// <c>deferredEntities: true</c>. Each
/// replaying <see cref="World"/> assigns its own local ids by mapping
/// <c>seq→local real</c>. Two hosts replaying the same delta will
/// converge to identical world state even though entity ids may differ.
/// </item>
/// <item>
/// <b>Real-id delta</b>: produced by
/// <see cref="CommandStream.Snapshot"/> on a stream constructed with
/// <c>deferredEntities: false</c> (default). Ids are already resolved by the producer. Mirror clients
/// must have synchronized id allocators (e.g. by replaying every frame
/// since frame 0). The replay system enforces this
/// invariant and throws if the allocator has diverged.
/// </item>
/// </list>
/// </remarks>
public sealed class FrameDelta
{
    /// <summary>
    /// Maximum produced or accepted wire size for a single frame delta (16 MiB).
    /// Prevents local producers and untrusted wire data from exceeding the
    /// frame memory budget. Callers may enforce a smaller transport budget.
    /// </summary>
    public static readonly int MaxFrameBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Maximum produced or accepted operation count per frame delta (1 million).
    /// Prevents local producers and untrusted wire data from exhausting CPU in
    /// the decoder loop. Callers may enforce a smaller transport budget.
    /// </summary>
    public static readonly int MaxOpsPerFrame = 1_000_000;

    // Limit violations. Both limits are fixed, so a receiver only states the
    // violation; a producer also says how to bring its frame back under budget.
    private static string FrameBytesViolation(long bytes) =>
        $"FrameDelta exceeds MaxFrameBytes budget ({bytes} > {MaxFrameBytes}).";

    private static string OpsViolation() =>
        $"FrameDelta exceeds MaxOpsPerFrame budget ({MaxOpsPerFrame} ops).";

    [DoesNotReturn]
    private static void ThrowProducerFrameBytesExceeded(long bytes) =>
        throw new InvalidOperationException(
            FrameBytesViolation(bytes) + " Split commands across frames or reduce component payload.");

    [DoesNotReturn]
    private static void ThrowProducerOpsExceeded() =>
        throw new InvalidOperationException(
            OpsViolation() + " Split commands across frames.");

    internal byte[] _buffer = Array.Empty<byte>();
    internal int _length;
    internal int _opCount;

    internal void EnsureCapacity(int capacityHint)
    {
        if (capacityHint > _buffer.Length)
            Reallocate(Math.Min(capacityHint, MaxFrameBytes));
    }

    /// <summary>
    /// Resets this delta for reuse. The internal buffer is kept (no shrink)
    /// so the next <see cref="Deserialize"/> or <c>SnapshotInto</c>
    /// can reuse capacity.
    /// </summary>
    internal void Clear()
    {
        _length = 0;
        _opCount = 0;
    }

    /// <summary>
    /// Gets the total number of operations in this delta; bounded by
    /// <see cref="MaxOpsPerFrame"/>.
    /// </summary>
    public int OperationCount => _opCount;

    /// <summary>
    /// Gets whether this delta has no operations.
    /// </summary>
    public bool IsEmpty => _opCount == 0;

    // ── Network serialization ──────────────────────────────────────────

    /// <summary>
    /// Exposes the packed buffer for zero-copy transmission.
    /// The returned span is the wire format —send it as-is over the network.
    /// </summary>
    /// <remarks>
    /// <b>Cross-process contract:</b> the wire format encodes
    /// <see cref="Core.ComponentType"/> values as process-local integer ids.
    /// Both peers must have identical <see cref="ComponentRegistry"/> state
    /// (same types registered in the same order) before exchanging deltas,
    /// otherwise component ids will be silently misinterpreted. For same-binary
    /// lockstep this holds automatically (deterministic code paths). For
    /// cross-version scenarios, use <see cref="MiniArch.ComponentSchema.Fingerprint"/>
    /// as a debugging aid to verify registry state.
    /// </remarks>
    public ReadOnlySpan<byte> AsSpan() => new(_buffer, 0, _length);

    /// <summary>
    /// Deserializes wire bytes into this existing <see cref="FrameDelta"/>,
    /// reusing its internal buffer when capacity is sufficient.
    /// After warmup (buffer sized), repeated calls are zero-allocation.
    /// </summary>
    /// <remarks>
    /// The delta retains its own copy of the wire data —no external span is
    /// borrowed. On return, <see cref="AsSpan"/> exposes the deserialized bytes.
    /// <para/>
    /// See <see cref="AsSpan"/> for the cross-process
    /// <see cref="ComponentRegistry"/> synchronization contract —the same
    /// constraint applies on receive.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="wire"/> exceeds <see cref="MaxFrameBytes"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The wire data is structurally malformed (truncated, oversized varints,
    /// unknown op kinds, etc.).
    /// </exception>
    public void Deserialize(ReadOnlySpan<byte> wire)
    {
        if (wire.Length > MaxFrameBytes)
            throw new ArgumentException(FrameBytesViolation(wire.Length), nameof(wire));

        // Ensure buffer capacity without shrinking.
        if (_buffer.Length < wire.Length)
            _buffer = new byte[wire.Length];

        wire.CopyTo(_buffer);
        _length = wire.Length;

        // Compute _opCount during the validation scan; only commit on success.
        // If the scan throws (malformed wire), reset state so the instance
        // remains in a well-defined empty state.
        int computedOpCount;
        try
        {
            computedOpCount = CountOperations();
        }
        catch
        {
            _length = 0;
            _opCount = 0;
            throw;
        }
        _opCount = computedOpCount;
    }

    // Kept out of Deserialize so the decode loop is not inside a try region,
    // where the JIT keeps the cursor in memory instead of registers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int CountOperations()
    {
        var count = 0;
        var decoder = GetDecoder();
        while (decoder.MoveNext())
        {
            count++;
            switch (decoder.Kind)
            {
                case DeltaOpKind.Add:
                case DeltaOpKind.Set:
                    decoder.SkipData();
                    break;
                case DeltaOpKind.Remove:
                    decoder.ReadComponentType();
                    break;
                case DeltaOpKind.Create:
                    decoder.SkipCreatePayload();
                    break;
            }
        }
        return count;
    }

    // ── Validation (defense-in-depth for untrusted deltas) ─────────────

    /// <summary>
    /// Maximum placeholder sequence number allowed in <see cref="Validate"/>.
    /// Placeholder seq values above this are rejected as malformed.
    /// Equal to <see cref="MaxOpsPerFrame"/> since a single delta cannot
    /// produce more unique placeholders than operations.
    /// </summary>
    internal static readonly int MaxPlaceholderSeq = MaxOpsPerFrame;

    /// <summary>
    /// Validates structural integrity of this FrameDelta. Throws if the delta
    /// is malformed —missing or unterminated reservations, operations targeting
    /// placeholders before Create, non-Destroy operations targeting entities after
    /// Destroy, unresolved embedded placeholders, component data size mismatch,
    /// duplicate component types, unknown type ids, or invalid entity shapes.
    ///
    /// Call before <see cref="CommandStream.Replay(FrameDelta, bool)"/> for deltas
    /// received from another process. A local snapshot does not run full
    /// validation, so a delta produced from an illegal command sequence (for
    /// example one targeting a handle after Destroy) can fail this check; call
    /// <see cref="CommandStream.Validate"/> before snapshotting to catch that locally.
    /// </summary>
    /// <remarks>
    /// Walks the entire delta once (same cost as deserialization). Uses the
    /// global <see cref="ComponentRegistry"/> to resolve type sizes.
    /// Per-entity state machine: Reserve → Create|Release (terminal per reservation).
    /// Every reservation must reach a terminal operation within the same delta.
    /// Destroy ends the target handle's lifetime within this delta; repeated
    /// Destroy operations remain idempotent.
    /// <para/>
    /// <b>Limitations:</b> Validate only checks the delta's internal state
    /// machine (Reserve → Create|Release ordering, Destroy lifetime, payload sizes).
    /// It does <b>not</b> verify that the target <see cref="World"/>'s allocator state
    /// (free list, version counters) is compatible — a delta that passes
    /// <c>Validate()</c> may still cause <see cref="CommandStream.Replay(FrameDelta, bool)"/>
    /// to throw due to allocator mismatch. Use <see cref="FrameDelta"/> replay
    /// from frame 0, or bootstrap peer states with <see cref="WorldSnapshot.Load"/>
    /// before incremental replay.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The delta is structurally invalid.</exception>
    public void Validate()
    {
        if (_length < 0 || _length > MaxFrameBytes)
            throw new InvalidOperationException(FrameBytesViolation(_length));

        var decoder = GetDecoder();
        // Per-entity state machine; see StateReserved.
        var state = ValidationState.Rent();
        // Locals for the hot Add/Set path. The state changes only in the
        // Create and lifecycle branches, and each of those ops that passes
        // leaves an entry. Registered sizes and Entity-field offsets never
        // change, so a run of one type and size is checked once.
        var hasEntityState = false;
        int lastTypeId = -1, lastSize = -1;
        var lastHasEntityFields = false;

        while (decoder.MoveNext())
        {
            var entity = decoder.Entity;
            ValidateEntityShape(entity);
            var kind = decoder.Kind;
            switch (kind)
            {
                case DeltaOpKind.Add:
                case DeltaOpKind.Set:
                {
                    // Hot path, kept inline: with no entity state recorded yet
                    // and a real target the state-machine checks cannot fail,
                    // and a type without Entity fields has no embedded
                    // placeholders to check.
                    if (hasEntityState || entity.IsPlaceholder)
                        ValidateTargetState(entity, state);
                    var typeId = decoder.ReadVarint();
                    var dataSize = decoder.ReadVarint();
                    if (typeId != lastTypeId || dataSize != lastSize)
                    {
                        ValidateComponentSize(typeId, dataSize);
                        lastTypeId = typeId;
                        lastSize = dataSize;
                        lastHasEntityFields = !EntityFieldResolver.GetOffsets(new ComponentType(typeId)).IsEmpty;
                    }
                    var data = decoder.ReadBytes(dataSize);
                    if (lastHasEntityFields)
                        ValidateEmbeddedPlaceholders(new ComponentType(typeId), data, state);
                    break;
                }

                case DeltaOpKind.Remove:
                    if (hasEntityState || entity.IsPlaceholder)
                        ValidateTargetState(entity, state);
                    ValidateComponentType(decoder.ReadComponentType().Value);
                    break;

                case DeltaOpKind.Create:
                {
                    // A copy keeps the loop's decoder from being address-taken.
                    var payload = decoder;
                    ValidateCreate(ref payload, entity, state);
                    decoder = payload;
                    hasEntityState = true;
                    break;
                }

                default:
                    ValidateLifecycleOperation(kind, entity, state);
                    hasEntityState = true;
                    break;
            }
        }

        if (state.ReservedCount != 0)
        {
            throw new InvalidOperationException(
                $"FrameDelta contains {state.ReservedCount} Reserve operation(s) without a terminal Create or Release.");
        }

        ValidationState.Return(state);
    }

    // Lifecycle of an entity within one delta: Reserve, then Create or Release.
    // Destroyed is a flag on top: it can follow Create, or mark an entity that
    // existed before the frame (no lifecycle state).
    private const byte StateReserved = 1;
    private const byte StateCreated = 2;
    private const byte StateReleased = 3;
    private const byte LifecycleMask = 3;
    private const byte FlagDestroyed = 4;

    /// <summary>
    /// The state machine of <see cref="Validate"/>: one entry per entity the
    /// delta has touched. Reused per thread so a steady stream of validated
    /// frames does not allocate. A call that throws never returns its state,
    /// and a table that grew past <see cref="MaxRetainedEntries"/> is dropped,
    /// so one huge frame does not pin it on the thread.
    /// </summary>
    private sealed class ValidationState
    {
        private const int MaxRetainedEntries = 1 << 14;

        [ThreadStatic]
        private static ValidationState? t_cached;

        public readonly Dictionary<Entity, byte> Entities = new();

        // Entities in StateReserved.
        public int ReservedCount;

        // 0 when the delta has not touched the entity.
        public byte Of(Entity entity)
        {
            ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(Entities, entity);
            return Unsafe.IsNullRef(ref state) ? (byte)0 : state;
        }

        public static ValidationState Rent()
        {
            var state = t_cached ?? new ValidationState();
            t_cached = null;
            return state;
        }

        public static void Return(ValidationState state)
        {
            if (state.Entities.Count > MaxRetainedEntries)
                return;

            state.Entities.Clear();
            state.ReservedCount = 0;
            t_cached = state;
        }
    }

    // Add/Set/Remove target checks: not destroyed, then the state machine.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateTargetState(Entity entity, ValidationState state)
    {
        var current = state.Of(entity);
        if ((current & FlagDestroyed) != 0)
            throw new InvalidOperationException(
                $"Operation targets destroyed entity {entity}.");
        ValidateOperationTargetState(entity, current);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateCreate(ref OpDecoder decoder, Entity entity, ValidationState state)
    {
        ref var current = ref CollectionsMarshal.GetValueRefOrNullRef(state.Entities, entity);
        var value = Unsafe.IsNullRef(ref current) ? (byte)0 : current;
        if ((value & FlagDestroyed) != 0)
            throw new InvalidOperationException(
                $"Operation targets destroyed entity {entity}.");
        if (value != StateReserved)
            throw new InvalidOperationException(
                $"Create for entity {entity} without preceding Reserve.");
        current = StateCreated;
        state.ReservedCount--;
        ValidateCreatePayload(ref decoder, state);
    }

    // Reserve, Release and Destroy. On a throw the added entry is never read:
    // the state is not returned.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateLifecycleOperation(DeltaOpKind kind, Entity entity, ValidationState state)
    {
        ref var current = ref CollectionsMarshal.GetValueRefOrAddDefault(state.Entities, entity, out _);
        var value = current;
        if (kind != DeltaOpKind.Destroy && (value & FlagDestroyed) != 0)
            throw new InvalidOperationException(
                $"Operation targets destroyed entity {entity}.");

        switch (kind)
        {
            case DeltaOpKind.Reserve:
                if (value is StateCreated or StateReleased)
                    throw new InvalidOperationException(
                        $"Reserve for entity {entity} after its terminal operation.");
                if (value == StateReserved)
                    throw new InvalidOperationException(
                        $"Duplicate Reserve for entity {entity}.");
                current = StateReserved;
                state.ReservedCount++;
                break;

            case DeltaOpKind.Release:
                if (value != StateReserved)
                    throw new InvalidOperationException(
                        $"Release for entity {entity} without preceding Reserve.");
                current = StateReleased;
                state.ReservedCount--;
                break;

            case DeltaOpKind.Destroy:
                ValidateOperationTargetState(entity, value);
                current = (byte)(value | FlagDestroyed);
                break;

            default:
                // MoveNext already rejects unknown op kinds.
                break;
        }
    }

    private static void ValidateOperationTargetState(Entity entity, byte state)
    {
        var lifecycle = state & LifecycleMask;
        if (lifecycle == StateReserved)
        {
            throw new InvalidOperationException(
                $"Operation targets reserved entity {entity} before Create.");
        }

        if (lifecycle == StateReleased)
        {
            throw new InvalidOperationException(
                $"Operation targets released entity {entity}.");
        }

        if (entity.IsPlaceholder && lifecycle != StateCreated)
        {
            throw new InvalidOperationException(
                $"Operation targets placeholder {entity} without preceding Reserve and Create.");
        }
    }

    /// <summary>
    /// Validates entity handle shape: placeholder entities must have exactly
    /// <c>Id == -1</c> and <c>Version</c> within <see cref="MaxPlaceholderSeq"/>.
    /// Real entities must have <c>Id >= 0</c>. Rejects <c>Id &lt; -1</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateEntityShape(Entity entity)
    {
        var valid = entity.Id >= 0
            ? entity.Version > 0
            : entity.Id == -1 && (uint)entity.Version <= MaxPlaceholderSeq;
        if (!valid)
            ThrowInvalidEntityShape(entity);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidEntityShape(Entity entity)
    {
        if (entity.Id == -1)
            throw new InvalidOperationException(
                $"Placeholder entity seq={entity.Version} exceeds max ({MaxPlaceholderSeq}).");

        if (entity.Id < -1)
            throw new InvalidOperationException(
                $"Invalid entity id {entity.Id}: only -1 (placeholder) and >= 0 are valid.");

        throw new InvalidOperationException(
            $"Invalid real entity version {entity.Version}: versions must be positive.");
    }

    private static void ValidateCreatePayload(ref OpDecoder decoder, ValidationState state)
    {
        var compCount = decoder.ReadVarint();
        if (compCount == 0) return;

        // Up to 32 components: duplicate check by linear scan of a stack
        // buffer. Larger (rare or hostile) counts keep a set so the check
        // stays linear in the component count.
        const int MaxStackTypes = 32;
        Span<int> stackTypes = stackalloc int[MaxStackTypes];
        var seenTypes = compCount > MaxStackTypes ? new HashSet<int>() : null;
        for (var i = 0; i < compCount; i++)
        {
            var typeId = decoder.ReadVarint();
            bool duplicate;
            if (seenTypes is null)
            {
                duplicate = stackTypes[..i].Contains(typeId);
                stackTypes[i] = typeId;
            }
            else
            {
                duplicate = !seenTypes.Add(typeId);
            }

            if (duplicate)
                throw new InvalidOperationException(
                    $"Duplicate component type id {typeId} in Create op.");

            var dataSize = decoder.ReadVarint();
            ValidateComponentSize(typeId, dataSize);
            var data = decoder.ReadBytes(dataSize);
            ValidateEmbeddedPlaceholders(new ComponentType(typeId), data, state);
        }
    }

    private static void ValidateEmbeddedPlaceholders(
        ComponentType componentType,
        ReadOnlySpan<byte> data,
        ValidationState state)
    {
        foreach (var offset in EntityFieldResolver.GetOffsets(componentType))
        {
            var entity = MemoryMarshal.Read<Entity>(data[offset..]);
            if (!entity.IsPlaceholder)
                continue;

            ValidateEntityShape(entity);
            if ((state.Of(entity) & LifecycleMask) == 0)
            {
                throw new InvalidOperationException(
                    $"Component type id {componentType.Value} references embedded placeholder " +
                    $"{entity} without a preceding Reserve.");
            }
        }
    }

    private static void ValidateComponentType(int typeId)
    {
        if (!ComponentRegistry.Shared.TryGetType(new ComponentType(typeId), out _))
            throw new InvalidOperationException($"Unknown component type id {typeId}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateComponentSize(int typeId, int dataSize)
    {
        if (!ComponentSizeCache.TryGetSize(new ComponentType(typeId), out var expected) || dataSize != expected)
            ThrowComponentSizeMismatch(typeId, dataSize, expected);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowComponentSizeMismatch(int typeId, int dataSize, int expected)
    {
        // expected is 0 when the id is not registered (every size is at least 1).
        // Reuse the caller's lookup: a second one could see a type registered in
        // between and report a contradictory size.
        if (expected == 0)
            throw new InvalidOperationException($"Unknown component type id {typeId}.");

        throw new InvalidOperationException(
            $"Component type id {typeId} has size {expected} bytes, but delta declares {dataSize} bytes.");
    }

    // ── Writer API (used by CommandStream) ─────────────────────────────

    private void EnsureOperationCapacity(long operationBytes)
    {
        if (_opCount >= MaxOpsPerFrame)
            ThrowProducerOpsExceeded();

        if (operationBytes < 0 || _length < 0 || _length > MaxFrameBytes ||
            operationBytes > MaxFrameBytes - _length)
            ThrowProducerFrameBytesExceeded(_length + operationBytes);

        Grow((int)operationBytes);
    }

    private void Grow(int additionalBytes)
    {
        if (additionalBytes < 0 || _length < 0 || _length > MaxFrameBytes - additionalBytes)
            ThrowProducerFrameBytesExceeded((long)_length + additionalBytes);

        var needed = _length + additionalBytes;
        if (needed > _buffer.Length)
            Reallocate(Math.Max(needed, 256));
    }

    // One growth policy for presizing and for writes: at least double the
    // current buffer (so a reused target that grows a little every frame
    // reallocates O(log n) times; a fresh delta presizes exactly), capped at
    // MaxFrameBytes. Only the written prefix is copied.
    private void Reallocate(int needed)
    {
        var doubled = _buffer.Length > MaxFrameBytes / 2
            ? MaxFrameBytes
            : _buffer.Length * 2;
        var newSize = Math.Min(MaxFrameBytes, Math.Max(needed, doubled));
        var grown = new byte[newSize];
        _buffer.AsSpan(0, _length).CopyTo(grown);
        _buffer = grown;
    }

    // ── Entity Id encoding ──────────────────────────────────────────
    // Entity.Id in the wire format uses a +1 bias so that the common
    // placeholder value -1 encodes as 0 (1 varint byte) instead of the
    // 5 bytes that signed-varint would require. Real ids (>= 0) become
    // n+1, which is at most 1 byte larger than the raw id when the +1
    // pushes the value past a varint size boundary (e.g. 127 → 128).
    //
    // Version is always >= 0 and stored as a plain unsigned varint.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint EncodeEntityId(int id) => (uint)(id + 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEntityWireSize(Entity entity)
    {
        var encodedId = EncodeEntityId(entity.Id);
        return VarintSize((int)encodedId) + VarintSize(entity.Version);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEntityOperationWireSize(Entity entity) => 1 + GetEntityWireSize(entity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetRemoveOperationWireSize(Entity entity, ComponentType componentType) =>
        1 + GetEntityWireSize(entity) + VarintSize(componentType.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetComponentDataOperationWireSize(
        Entity entity, ComponentType componentType, int dataSize) =>
        1L + GetEntityWireSize(entity) + VarintSize(componentType.Value) +
        VarintSize(dataSize) + dataSize;

    private static long GetCreateOperationWireSize(
        Entity entity, ReadOnlySpan<ComponentSlice> components)
    {
        var operationBytes = 1L + GetEntityWireSize(entity) + VarintSize(components.Length);
        for (var i = 0; i < components.Length; i++)
        {
            ref readonly var component = ref components[i];
            operationBytes += VarintSize(component.Type.Value) +
                VarintSize(component.Size) + (long)component.Size;
        }
        return operationBytes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeEntityId(uint raw) => raw == 0 ? -1 : (int)(raw - 1);

    // Every Add* sizes its whole operation first, checks it once against the
    // frame budget and the buffer capacity (BeginOperation), then writes the
    // fields from that position. Varint writes are bounds-checked array stores
    // and payloads are copied through spans, so a sizing mistake throws instead
    // of writing past the buffer.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int BeginOperation(long operationBytes)
    {
        // Fast path: the operation fits in the current buffer and the frame
        // budget. Anything else (growth, a budget or op-count violation) goes
        // through EnsureOperationCapacity, which grows or throws.
        var length = _length;
        if (_opCount < MaxOpsPerFrame &&
            (ulong)operationBytes <= (ulong)(uint)(_buffer.Length - length) &&
            operationBytes <= MaxFrameBytes - length)
            return length;

        EnsureOperationCapacity(operationBytes);
        return _length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EndOperation(int end)
    {
        _length = end;
        _opCount++;
    }

    /// <summary>
    /// Writes an entity handle with Id bias +1 encoding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteEntityAt(byte[] buf, ref int pos, Entity e)
    {
        WriteVarintAt(buf, ref pos, (int)EncodeEntityId(e.Id));
        WriteVarintAt(buf, ref pos, e.Version);
    }

    internal void AddReserve(Entity e) => AddEntityOperation(DeltaOpKind.Reserve, e);

    internal void AddRelease(Entity e) => AddEntityOperation(DeltaOpKind.Release, e);

    internal void AddDestroy(Entity e) => AddEntityOperation(DeltaOpKind.Destroy, e);

    // The entity, Create and Remove writers are one out-of-line call per
    // operation with the budget check and varint writes inlined inside. If a
    // caller inlined several whole writers it would exhaust its inlining
    // budget, and the varint writes would become calls that keep the cursor
    // in memory.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddEntityOperation(DeltaOpKind kind, Entity e)
    {
        var pos = BeginOperation(GetEntityOperationWireSize(e));
        var buf = _buffer;
        buf[pos++] = (byte)kind;
        WriteEntityAt(buf, ref pos, e);
        EndOperation(pos);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void AddCreate(Entity e, ReadOnlySpan<ComponentSlice> components, ReadOnlySpan<byte> data)
    {
        var pos = BeginOperation(GetCreateOperationWireSize(e, components));
        var buf = _buffer;
        buf[pos++] = (byte)DeltaOpKind.Create;
        WriteEntityAt(buf, ref pos, e);
        WriteVarintAt(buf, ref pos, components.Length);
        foreach (ref readonly var c in components)
        {
            WriteVarintAt(buf, ref pos, c.Type.Value);
            WriteVarintAt(buf, ref pos, c.Size);
            if (c.Size > 0)
            {
                // The slices bounds-check both sides; CopySmall then moves the
                // usual 1-16 byte value without a Memmove call.
                var source = data.Slice(c.Offset, c.Size);
                var destination = buf.AsSpan(pos, c.Size);
                Archetype.CopySmall(ref MemoryMarshal.GetReference(destination), ref MemoryMarshal.GetReference(source), c.Size);
                pos += c.Size;
            }
        }
        EndOperation(pos);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void AddRemove(Entity e, ComponentType t)
    {
        var pos = BeginOperation(GetRemoveOperationWireSize(e, t));
        var buf = _buffer;
        buf[pos++] = (byte)DeltaOpKind.Remove;
        WriteEntityAt(buf, ref pos, e);
        WriteVarintAt(buf, ref pos, t.Value);
        EndOperation(pos);
    }

    /// <summary>
    /// Writes an Add or Set operation. Inlined into the typed component store
    /// writer, where the payload size is a constant: the size varint folds and
    /// the payload copy becomes a fixed-size move.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddComponentData(DeltaOpKind kind, Entity e, ComponentType t, ReadOnlySpan<byte> data)
    {
        var pos = BeginOperation(GetComponentDataOperationWireSize(e, t, data.Length));
        var buf = _buffer;
        buf[pos++] = (byte)kind;
        WriteEntityAt(buf, ref pos, e);
        WriteVarintAt(buf, ref pos, t.Value);
        WriteVarintAt(buf, ref pos, data.Length);
        data.CopyTo(buf.AsSpan(pos, data.Length));
        EndOperation(pos + data.Length);
    }

    // ── Decoder API ────────────────────────────────────────────────────

    internal OpDecoder GetDecoder() => new(_buffer, _length);

    /// <summary>
    /// Cursor-based decoder that reads operations from the packed buffer.
    /// Call <see cref="MoveNext"/> to advance, then read the current
    /// operation's payload using the type-specific read methods.
    /// Entity fields are decoded with the Id bias +1 wire format:
    /// (placeholder -1 → 0, real n → n+1), Version is a plain varint.
    /// </summary>
    internal struct OpDecoder
    {
        // Hot reads keep the cursor in a local and write _pos back once. A
        // varint of up to four bytes (any value below 2^28) decodes without a
        // loop when five bytes remain; anything else, and every malformed
        // input, goes through ReadVarintSlow, which re-reads from the start
        // with the full checks. Throws live in helpers so the hot methods stay
        // small enough to inline. Indexing stays bounds-checked: _end never
        // exceeds _buffer.Length.
        private readonly byte[] _buffer;
        private readonly int _end;
        private int _pos;
        private int _opCount;

        public DeltaOpKind Kind { get; private set; }
        public Entity Entity { get; private set; }

        internal OpDecoder(byte[] buffer, int length)
        {
            _buffer = buffer;
            _end = length;
            _pos = 0;
            _opCount = 0;
            Kind = default;
            Entity = default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            var pos = _pos;
            if (pos >= _end) return false;
            if (++_opCount > MaxOpsPerFrame)
                ThrowOpsViolation();
            var opByte = _buffer[pos];
            // Reject unknown op kinds loudly. For lockstep/multiplayer, a peer
            // that silently skips an op it does not understand will desync.
            // Failing fast surfaces version mismatches at the first unknown op
            // instead of producing a subtly corrupted world.
            if ((uint)(opByte - 1) > 8u || opByte is 0x04 or 0x05)
                ThrowInvalidOpKind(opByte, pos);
            pos++;
            var rawId = ReadVarintAt(ref pos);
            var version = ReadVarintAt(ref pos);
            _pos = pos;
            Kind = (DeltaOpKind)opByte;
            Entity = new Entity(DecodeEntityId((uint)rawId), version);
            return true;
        }

        /// <summary>
        /// Reads a varint from the buffer at the current position and advances.
        /// Returns a value in [0, int.MaxValue]; throws if the varint is truncated
        /// (extends past end of buffer) or malformed (exceeds 5 bytes, or
        /// encodes a value above int.MaxValue). Every count, size and length
        /// the decoder reads therefore needs no separate negative check.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadVarint()
        {
            var pos = _pos;
            var value = ReadVarintAt(ref pos);
            _pos = pos;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly int ReadVarintAt(ref int pos)
        {
            var buf = _buffer;
            if (_end - pos >= 5)
            {
                int b = buf[pos];
                if (b < 0x80) { pos += 1; return b; }
                var result = b & 0x7F;
                b = buf[pos + 1];
                result |= (b & 0x7F) << 7;
                if (b < 0x80) { pos += 2; return result; }
                b = buf[pos + 2];
                result |= (b & 0x7F) << 14;
                if (b < 0x80) { pos += 3; return result; }
                b = buf[pos + 3];
                result |= (b & 0x7F) << 21;
                if (b < 0x80) { pos += 4; return result; }
            }
            // The slow path takes pos by value and returns the value and the
            // new position packed together, so the caller's cursor is never
            // address-taken and stays in a register.
            var packed = ReadVarintSlow(buf, _end, pos);
            pos = (int)(packed >> 32);
            return (int)(uint)packed;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong ReadVarintSlow(byte[] buf, int end, int pos)
        {
            var startPos = pos;
            int result = 0;
            int shift = 0;
            for (var i = 0; i < 5; i++)
            {
                if (pos >= end)
                    ThrowTruncatedVarint(startPos);
                var b = buf[pos++];
                result |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    // LEB128 can encode unsigned values > int.MaxValue in 5 bytes.
                    // When the high bit (bit 31) is set, result becomes negative,
                    // which would cause downstream IndexOutOfRangeException or
                    // corruption when used as an array index. Reject early.
                    if (result < 0)
                        ThrowVarintAboveIntMax(startPos, result);
                    return ((ulong)(uint)pos << 32) | (uint)result;
                }
                shift += 7;
            }
            // 5 bytes consumed but continuation bit still set: the producer is
            // encoding a value wider than 32 bits, or the stream is corrupt.
            ThrowVarintTooWide(startPos);
            return 0;
        }

        /// <summary>
        /// Reads the component type for Add/Set/Remove operations.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComponentType ReadComponentType() => new(ReadVarint());

        /// <summary>
        /// Reads length bytes from the buffer without a length prefix.
        /// Callers pass a <see cref="ReadVarint"/> result; any length beyond the
        /// remaining bytes (a negative one included) throws as truncated.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> ReadBytes(int length)
        {
            if (length == 0) return ReadOnlySpan<byte>.Empty;
            var pos = _pos;
            if ((uint)length > (uint)(_end - pos))
                ThrowTruncatedData(pos, length, _end - pos);
            _pos = pos + length;
            return new ReadOnlySpan<byte>(_buffer, pos, length);
        }

        /// <summary>
        /// Skips over the data payload for the current Add/Set operation.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SkipData()
        {
            var pos = _pos;
            ReadVarintAt(ref pos); // ComponentType
            var size = ReadVarintAt(ref pos);
            if ((uint)size > (uint)(_end - pos))
                ThrowTruncatedSkip("SkipData", pos, size, _end - pos);
            _pos = pos + size;
        }

        /// <summary>
        /// Skips past a Create operation's component payload.
        /// </summary>
        public void SkipCreatePayload()
        {
            var pos = _pos;
            var count = ReadVarintAt(ref pos);
            for (var i = 0; i < count; i++)
            {
                ReadVarintAt(ref pos); // type
                var size = ReadVarintAt(ref pos);
                if ((uint)size > (uint)(_end - pos))
                {
                    _pos = pos;
                    ThrowTruncatedSkip("SkipCreatePayload", pos, size, _end - pos);
                }
                pos += size;
            }
            _pos = pos;
        }

        /// <summary>
        /// Reads a Create op's component entries in one pass: each type, data
        /// size and data offset, leaving the cursor after the payload. Same
        /// checks and messages as <see cref="ReadComponentType"/>,
        /// <see cref="ReadVarint"/> and <see cref="ReadBytes"/> in sequence.
        /// </summary>
        public void ReadCreateComponents(Span<ComponentType> types, Span<int> sizes, Span<int> offsets)
        {
            var pos = _pos;
            for (var i = 0; i < types.Length; i++)
            {
                types[i] = new ComponentType(ReadVarintAt(ref pos));
                var size = ReadVarintAt(ref pos);
                if ((uint)size > (uint)(_end - pos))
                    ThrowTruncatedData(pos, size, _end - pos);
                sizes[i] = size;
                offsets[i] = pos;
                pos += size;
            }
            _pos = pos;
        }

        public readonly int CurrentPosition => _pos;

        /// <summary>End of the delta's bytes (exclusive).</summary>
        public readonly int End => _end;

        [DoesNotReturn]
        private static void ThrowOpsViolation() =>
            throw new InvalidOperationException(OpsViolation());

        [DoesNotReturn]
        private static void ThrowInvalidOpKind(byte opByte, int offset)
        {
            if (opByte is 0x04 or 0x05)
                throw new InvalidOperationException(
                    $"FrameDelta hierarchy op kind 0x{opByte:X2} at offset {offset} is no longer supported; built-in hierarchy support was removed.");
            throw new InvalidOperationException(
                $"Unknown FrameDelta op kind 0x{opByte:X2} at offset {offset}. " +
                "This typically indicates a version mismatch between the delta producer and consumer.");
        }

        [DoesNotReturn]
        private static void ThrowTruncatedVarint(int startPos) =>
            throw new InvalidOperationException(
                $"Truncated FrameDelta: varint extends past end of buffer at offset {startPos}.");

        [DoesNotReturn]
        private static void ThrowVarintAboveIntMax(int startPos, int decoded) =>
            throw new InvalidOperationException(
                $"Malformed FrameDelta: varint at offset {startPos} encodes a " +
                $"value that exceeds int.MaxValue (decoded as {decoded}).");

        [DoesNotReturn]
        private static void ThrowVarintTooWide(int startPos) =>
            throw new InvalidOperationException(
                $"Malformed FrameDelta: varint exceeds 32-bit range at offset {startPos}.");

        [DoesNotReturn]
        private static void ThrowTruncatedData(int offset, int need, int remaining) =>
            throw new InvalidOperationException(
                $"Truncated FrameDelta: insufficient data bytes at offset {offset} " +
                $"(need {need} bytes, {remaining} remaining).");

        [DoesNotReturn]
        private static void ThrowTruncatedSkip(string method, int offset, int need, int remaining) =>
            throw new InvalidOperationException(
                $"Truncated FrameDelta in {method} at offset {offset} " +
                $"(need {need} bytes, {remaining} remaining).");
    }

    // ── Varint helpers ─────────────────────────────────────────────────

    /// <summary>
    /// Returns the number of bytes needed to encode a LEB128 varint.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int VarintSize(int value)
    {
        if (value < 0) return 5; // negative —bit 31 set, always 5 bytes
        if (value < 128) return 1;
        if (value < 16384) return 2;
        if (value < 2097152) return 3;
        if (value < 268435456) return 4;
        return 5;
    }

    /// <summary>
    /// Writes a LEB128 varint into buf at pos and advances pos. Values below
    /// 2^21 are written inline; wider ones go through a helper that takes pos
    /// by value, so the caller's cursor is never address-taken and stays in a
    /// register. Writers pass the buffer as a local, loaded once after
    /// BeginOperation; reading the field here would reload it after every store.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteVarintAt(byte[] buf, ref int pos, int value)
    {
        var v = (uint)value;
        if (v < 0x80)
        {
            buf[pos] = (byte)v;
            pos += 1;
        }
        else if (v < 0x4000)
        {
            buf[pos] = (byte)(v | 0x80);
            buf[pos + 1] = (byte)(v >> 7);
            pos += 2;
        }
        else if (v < 0x200000)
        {
            buf[pos] = (byte)(v | 0x80);
            buf[pos + 1] = (byte)((v >> 7) | 0x80);
            buf[pos + 2] = (byte)(v >> 14);
            pos += 3;
        }
        else
        {
            pos = WriteVarintSlow(buf, pos, v);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WriteVarintSlow(byte[] buf, int pos, uint value)
    {
        while (value >= 0x80)
        {
            buf[pos++] = (byte)(value | 0x80);
            value >>= 7;
        }
        buf[pos++] = (byte)value;
        return pos;
    }
}

// ── Op kind enum ───────────────────────────────────────────────────────

internal enum DeltaOpKind : byte
{
    Reserve = 0x01,
    Release = 0x02,
    Create = 0x03,
    // 0x04 and 0x05 were hierarchy operations; never reuse them.
    Add = 0x06,
    Set = 0x07,
    Remove = 0x08,
    Destroy = 0x09,
}

// ── Create component (type + location of its value in the payload buffer) ──

internal readonly record struct ComponentSlice(ComponentType Type, int Offset, int Size);
