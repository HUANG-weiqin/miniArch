using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniArch.Core;

public sealed partial class CommandStream
{
    // ── Submit ────────────────────────────────────────────────────────

    /// <summary>
    /// Runs the stream's explicit semantic validation stages in deterministic
    /// order: batch dedup scan + embedded placeholder lifecycle, component store
    /// presence validation. Idempotent: running
    /// <see cref="Validate"/> before <see cref="Submit"/> does not change the result
    /// <see cref="Submit"/> produces.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Side effects are limited to idempotent internal preparation
    /// (<see cref="PrepareStores"/>: prune stale store commands and build
    /// set-location cache scratch). No command is consumed
    /// and no <see cref="World"/> state is mutated.
    /// </para>
    /// <para>
    /// Any invalid state throws <see cref="InvalidOperationException"/> at the
    /// first violation, with the violating entity id and/or component type in the
    /// message.
    /// </para>
    /// <para>
    /// <b>Not covered.</b> Slot-reservation state and the FrameDelta budget
    /// (<see cref="FrameDelta.MaxFrameBytes"/>/<see cref="FrameDelta.MaxOpsPerFrame"/>)
    /// are checked by the consume path, not by
    /// <see cref="Validate"/>.
    /// </para>
    /// </remarks>
    public void Validate()
    {
        ThrowIfStaleFrame();
        PrepareStores(buildSetLocationCache: true);
        if (!HasAnyCommands())
            return;

        // Keep a deterministic first-violation order: embedded placeholder
        // lifecycle (with last-wins batch dedup), then component store presence.
        PreflightEntityReferences(useFlagFastPath: false);
        PreflightComponentStores();
    }

    /// <summary>
    /// Applies all recorded commands to the world and returns true if any work was performed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Component-presence validation is opt-in.</b> <see cref="Submit"/>
    /// does not run the component store presence preflight. Recorded-command
    /// errors surface at their apply-time consumption
    /// point instead of before any world mutation, and earlier commands may
    /// already be applied before the violation is detected (partial application;
    /// reserved ids are released by the internal cleanup). Call
    /// <see cref="Validate"/> before <see cref="Submit"/> to check its documented
    /// semantic contracts up front, at the first violation, without world mutation.
    /// </para>
    /// <para>
    /// Mandatory producer checks reject invalid Destroy endpoints and component
    /// references to a cancelled/unknown deferred placeholder,
    /// and genuinely unresolvable component layouts (for example Entity-bearing
    /// LayoutKind.Auto).
    /// These are rejected in the consume path before deferred id reservation,
    /// free-list realignment and materialization. Failure cleanup still releases
    /// real ids reserved during recording; no allocator rollback is promised.
    /// Entity-reference checks use the same contract as explicit validation,
    /// including the message text from <see cref="Validate"/>, so a
    /// violating frame can never be applied locally or emitted into a
    /// <see cref="FrameDelta"/> that a replaying host would reject.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A recorded command violates its consume-time contract: a component value
    /// references a cancelled or unknown deferred placeholder (rejected before
    /// deferred resolution and application), an Add targets an existing component or a Set targets a
    /// missing component (these surface at apply time, after earlier commands
    /// may have been applied). Use
    /// <see cref="Validate"/> to preflight component presence without world mutation.
    /// </exception>
    public bool Submit()
    {
        ThrowIfStaleFrame();
        PrepareStores(buildSetLocationCache: true);
        if (!HasAnyCommands())
            return false;

        var submitted = false;
        try
        {
            // Order matches EmitPrepared: Create —Ops —Destroy.
            // Keeping Submit and Snapshot aligned lets hosts use Submit on source and
            // Replay on replica without diverging for combined command patterns.
            //
            // Component-presence validation is opt-in via Validate(). Mandatory
            // slot and entity-reference checks run before free-list
            // alignment, deferred resolution, then materialize/apply/destroy.
            //
            // Before any free-list mutations, align the cancelled-batch entries to
            // match the wire emission order. CancelPendingEntity pushes free-list
            // entries in user destroy-order during recording, but Replay processes
            // Release ops in batch (creation) order. The batch-order realignment
            // below corrects this divergence so the source's free-list matches the
            // shadow's after Replay.
            //
            // Entity-reference / layout rejection is flag-driven: the
            // record path probes component values and explicit endpoints, setting
            // a frame flag only when a reference may need validation (or a component
            // layout is unresolvable). The scan below runs the full last-wins
            // pass only for flagged frames — before id reservation, free-list
            // realignment and materialization. The finally block retains the
            // failure cleanup for reservations made during recording.
            PreValidatePendingSlots();
            PreflightEntityReferences();
            AlignCancelledBatchFreeListOrder();
            ResolveDeferredCreates();
            ApplyPrepared();
            submitted = true;
        }
        finally
        {
            Clear(releaseReserved: !submitted);
        }
        return true;
    }

    /// <summary>
    /// Realigns free-list entries for cancelled pending entities to match the
    /// batch (creation) order, ensuring the source's free-list ordering is
    /// identical to the shadow's after Replay.
    /// </summary>
    /// <remarks>
    /// When a pending entity is destroyed during recording,
    /// <see cref="CancelPendingEntity"/> calls
    /// <see cref="World.ReleaseReservedEntity"/> immediately, pushing the
    /// entity's slot to the free-list in user destroy-order. The FrameDelta
    /// wire, however, emits Release ops in batch (creation) order. During
    /// Replay, the shadow processes these Release ops in batch order.
    /// When creates and cancels are interleaved in different user ordering,
    /// the free-list tail diverges —adjacent entries are swapped.
    ///
    /// This method walks cancelled batches in creation order and re-appends
    /// each cancelled entity's free-list entry (if still present —it may have
    /// been consumed by a later Create). The result: cancelled entities that
    /// survive to frame end in the free-list are ordered by batch index, matching
    /// the Replay's Release order. Regular destroys (non-pending) are pushed
    /// later by <see cref="ApplyPrepared"/>, also in emit order.
    /// </remarks>
    private void AlignCancelledBatchFreeListOrder()
    {
        if (_cancelledBatchCount == 0)
            return;

        // Walk cancelled batches in creation (batch) order.
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            if (!_batchCanceled[i])
                continue;

            var entity = _batchEntities[i];
            if (entity.Id < 0)
                continue; // deferred placeholder —no free-list push during record

            // CancelPendingEntity increments version before pushing.
            var expectedVersion = entity.Version == int.MaxValue ? 1 : entity.Version + 1;
            _world.RepushFreeEntry(entity.Id, expectedVersion);
        }
    }

    private bool HasAnyCommands()
    {
        if (_pendingBatchCount > 0 || _destroyCount > 0)
            return true;
        if (_hasStoreCommands)
            return true;
        return false;
    }

    /// <summary>
    /// Pre-validates that all non-cancelled pending batches still have their slots
    /// in reserved state before any materialization occurs. Throws
    /// <see cref="InvalidOperationException"/> if a slot is no longer reserved,
    /// preventing partial materialization without rollback.
    /// </summary>
    /// <remarks>
    /// This is defense-in-depth. In normal use, reserved slots stay reserved until
    /// materialized. The check guards against external corruption or internal
    /// inconsistency (e.g. a slot released by mistake between recording and submit).
    /// Cancelled batches are intentionally skipped; their reservations may have
    /// been released by design.
    /// <para>
    /// Each consume entry runs it once, first: between this check and
    /// materialization the stream only realigns the free list and reserves
    /// fresh ids for placeholders, neither of which can release a pending slot.
    /// </para>
    /// </remarks>
    private void PreValidatePendingSlots()
    {
        // Fast path: no release has happened since our last epoch sync,
        // so all pending slots are still guaranteed to be reserved.
        if (_world.ReservedReleaseEpoch == _submitEpoch)
            return;

        for (var i = 0; i < _pendingBatchCount; i++)
        {
            if (_batchCanceled[i]) continue;
            var entity = _batchEntities[i];
            if (entity.Id < 0) continue; // deferred placeholder, not yet resolved
            if (!_world.IsSlotReserved(entity))
            {
                throw new InvalidOperationException(
                    $"Pending entity {entity} (batch {i}) is no longer in reserved state. " +
                    "Cannot materialize a slot that is not reserved.");
            }
        }

        _submitEpoch = _world.ReservedReleaseEpoch;
    }

    private void PreflightComponentStores()
    {
        var useSetLocationCache = CanReuseSetLocationCache();

        var required = _world.EntitySlotCount;
        if (_preflightGenerations.Length < required)
        {
            var newLength = ArrayGrowth.NextLength(_preflightGenerations.Length, required, 16);
            Array.Resize(ref _preflightGenerations, newLength);
            Array.Resize(ref _preflightPresence, newLength);
        }

        foreach (var store in _stores)
        {
            if (store?.HasCommands != true)
                continue;

            if (_preflightEpoch == int.MaxValue)
            {
                Array.Clear(_preflightGenerations);
                _preflightEpoch = 1;
            }
            else
            {
                _preflightEpoch++;
            }

            store.PreflightValidate(
                _world, _preflightGenerations, _preflightPresence, _preflightEpoch, useSetLocationCache);
        }
    }

    private void PreflightEntityReferences(bool useFlagFastPath = true)
    {
        // The record path flags only frames with an invalid explicit Destroy
        // endpoint, a component placeholder, or a genuinely unresolvable Entity
        // layout such as Entity-bearing LayoutKind.Auto. Validate() passes
        // useFlagFastPath: false for an explicit full scan.
        if (useFlagFastPath && !_mayNeedEntityReferencePreflight)
            return;

        RejectBatchEmbeddedPlaceholders();

        foreach (var store in _stores)
        {
            if (store?.HasCommands == true)
                store.PreflightEmbeddedPlaceholders(this);
        }

        RejectInvalidDestroyEntities();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FlagFrameIfEntityEndpointNeedsPreflight(Entity entity)
    {
        if (!entity.IsValid && !_mayNeedEntityReferencePreflight)
            _mayNeedEntityReferencePreflight = true;
    }

    /// <summary>
    /// Record-path probe: sets the frame flag when a written component value
    /// may contain a placeholder ref (or its layout cannot be verified), so the
    /// submit/snapshot scan skips its full pass for placeholder-free frames. Never
    /// throws; layout-verification failures surface at the scan's original timing,
    /// before any world/allocator mutation. Per-type verdict via
    /// <see cref="FieldKinds{T}"/> —a static field read (no array lookup) —so the
    /// placeholder-free hot path costs one hoistable read + one perfectly predicted
    /// branch. The flag is monotonic within a frame, so probing stops after the
    /// first hit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FlagFrameIfMayContainPlaceholder<T>(in T data) where T : unmanaged
    {
        // A single readonly static field read per written value. Types without
        // Entity fields (the common case) pay one load + one perfectly predicted
        // branch. Types with Entity fields probe each field for a placeholder and
        // set the frame flag (monotonic, so probing stops after the first hit).
        // Unresolvable layouts set HasEntityFields conservatively, so the consume-
        // time scan runs and throws the layout error at its original timing.
        if (!FieldKinds<T>.HasEntityFields || _mayNeedEntityReferencePreflight)
            return;

        var offsets = FieldKinds<T>.Offsets;
        if (offsets.Length == 0)
        {
            _mayNeedEntityReferencePreflight = true;
            return;
        }

        var bytes = MemoryMarshal.AsBytes(
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in data), 1));
        for (var i = 0; i < offsets.Length; i++)
        {
            if (MemoryMarshal.Read<Entity>(bytes[offsets[i]..]).IsPlaceholder)
            {
                _mayNeedEntityReferencePreflight = true;
                return;
            }
        }
    }

    /// <summary>
    /// Non-generic record-path probe for raw/dynamic component values imported
    /// into the batch buffer (Clone's archetype raw copy — see
    /// <see cref="CloneMaterializedComponents"/>). Same contract as the generic
    /// probe, but takes a <see cref="ComponentType"/> + raw bytes because Clone
    /// copies bytes, not typed values. <see cref="EntityFieldResolver.GetOffsets"/>
    /// returns all Entity offsets, including nested value structs and InlineArray
    /// elements; success flags the frame only when one of those fields holds a
    /// placeholder. A genuine layout failure (for example Entity-bearing
    /// LayoutKind.Auto) is caught and flagged conservatively — probing never
    /// throws, the consume-time scan surfaces the layout error at its original
    /// timing (before any world/allocator mutation). Monotonic frame flag:
    /// probing stops after the first hit.
    /// </summary>
    private void FlagFrameIfMayContainPlaceholder(ComponentType type, ReadOnlySpan<byte> data)
    {
        // Monotonic flag: once set, later probes have nothing to add.
        if (_mayNeedEntityReferencePreflight)
            return;

        ReadOnlySpan<int> offsets;
        try
        {
            offsets = EntityFieldResolver.GetOffsets(type);
        }
        catch (InvalidOperationException)
        {
            // Genuine layout failure: conservative —force the frame scan, which
            // throws the layout error at its original timing (before any
            // world/allocator mutation), mirroring FieldKinds<T>.
            _mayNeedEntityReferencePreflight = true;
            return;
        }

        if (offsets.IsEmpty)
            return;

        for (var i = 0; i < offsets.Length; i++)
        {
            if (MemoryMarshal.Read<Entity>(data[offsets[i]..]).IsPlaceholder)
            {
                _mayNeedEntityReferencePreflight = true;
                return;
            }
        }
    }

    private void RejectInvalidDestroyEntities()
    {
        for (var i = 0; i < _destroyCount; i++)
        {
            var entity = _destroyEntities[i];
            if (!entity.IsValid)
                throw new InvalidOperationException(
                    $"Destroy has invalid entity {entity}; real entities require Id >= 0 and Version > 0.");
        }
    }

    // ── Consume-side entity-reference / layout rejection ─────────────
    //
    // Runs in the consume path (Submit / Snapshot / SnapshotInto) before any id
    // reservation, free-list realignment, materialization or delta emission.
    // Rejects: (a) invalid explicit Destroy
    // endpoints, (b) component values
    // referencing a cancelled/unknown placeholder, and (c) component types whose
    // layout cannot be resolved (for example Entity-bearing LayoutKind.Auto) —
    // the same contract and message text as Validate(). Because it runs before
    // ResolveDeferredCreates, a rejection consumes no allocator id/version
    // and prevents source/replica divergence.

    /// <summary>
    /// True when <paramref name="embedded"/> is a placeholder created by this
    /// frame's deferred Create (same stream, not cancelled) —still legal at
    /// consume-entry time; it is replaced with a real id by
    /// <see cref="ResolveDeferredCreates"/> before materialization/emission.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsValidDeferredPlaceholder(Entity embedded)
    {
        var seq = embedded.Version;
        if ((uint)seq >= (uint)_deferredSeq)
            return false;
        var batchIdx = _pendingBatchDeferredArr[seq];
        return (uint)batchIdx < (uint)_pendingBatchCount &&
            !_batchCanceled[batchIdx];
    }

    /// <summary>
    /// Rejects a component value whose effective <see cref="Entity"/> fields
    /// reference a cancelled or unknown deferred placeholder. Shared message
    /// text with the store-level check, so Validate() and the consume path fail
    /// identically. <paramref name="owner"/> is the entity the value belongs to.
    /// </summary>
    private void RejectEmbeddedPlaceholders(
        ReadOnlySpan<byte> data, ComponentType componentType, ReadOnlySpan<int> offsets, Entity owner)
    {
        foreach (var offset in offsets)
        {
            var embedded = MemoryMarshal.Read<Entity>(data[offset..]);
            if (!embedded.IsPlaceholder)
                continue;
            if (IsValidDeferredPlaceholder(embedded))
                continue;

            throw new InvalidOperationException(
                $"Component type id {componentType.Value} on entity {owner} references " +
                $"cancelled or unknown placeholder {embedded}.");
        }
    }

    /// <summary>
    /// Scans every non-cancelled pending batch's final component values,
    /// rejecting cancelled/unknown embedded placeholder refs and unresolvable
    /// layouts. Runs from <see cref="PreflightEntityReferences"/> only for flagged
    /// frames and for Validate, so it is off the placeholder-free hot path.
    /// </summary>
    private void RejectBatchEmbeddedPlaceholders()
    {
        for (var i = 0; i < _pendingBatchCount; i++)
        {
            if (_batchCanceled[i])
                continue;

            var current = _batchHeads[i];
            while (current >= 0)
            {
                ref var component = ref _batchComps[current];
                // Throws for an unresolvable Entity-bearing layout (for
                // example LayoutKind.Auto), the same contract as Validate().
                var offsets = EntityFieldResolver.GetOffsets(component.Type);
                if (!offsets.IsEmpty)
                {
                    RejectEmbeddedPlaceholders(
                        new ReadOnlySpan<byte>(_batchBuf, component.Offset, component.Size),
                        component.Type, offsets, _batchEntities[i]);
                }
                current = component.Next;
            }
        }
    }

    // ── Snapshot ──────────────────────────────────────────────────────

    /// <summary>
    /// Produces a <see cref="FrameDelta"/> from the recorded commands without
    /// applying them to the local <see cref="World"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A stream constructed with <c>deferredEntities: false</c> (default) emits a
    /// <b>real-id delta</b>: entities carry the ids this host reserved while recording.
    /// A stream constructed with <c>deferredEntities: true</c> emits a
    /// <b>placeholder delta</b>: each replaying host assigns its own local ids in
    /// deterministic order, which is the lockstep-safe path for multi-host scenarios.
    /// </para>
    /// <para>
    /// Relay-only use (produce a delta without applying it locally): call
    /// <c>Snapshot()</c> then <c>Clear()</c>. On a placeholder stream, <c>Clear()</c>
    /// keeps this frame's <see cref="Track"/> registrations; call
    /// <c>Replay(delta, resolveSlots: true)</c> on this stream before its next
    /// <c>Clear</c> or consume call to resolve them. The delta's object identity does
    /// not matter: a deserialized copy with the same bytes resolves identically.
    /// Peers replay with <c>resolveSlots: false</c>. A real-id stream applies its own
    /// frame with <see cref="Submit"/>, not by replaying its own delta: an
    /// authoritative host that applies a frame and forwards it to mirrors calls
    /// <see cref="SnapshotInto"/> and then <see cref="Submit"/>.
    /// </para>
    /// <para>
    /// Snapshot does not check component presence (an Add of an existing component,
    /// a Set of a missing one), so a violating frame can emit a delta whose replay
    /// fails on a receiving host. Call <see cref="Validate"/> first to reject those
    /// up front. No rejection listed under the exception mutates the
    /// <see cref="World"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The frame was recorded before <see cref="World.RestoreState"/>; a Destroy
    /// targets an invalid entity handle; a component value references a cancelled
    /// or unknown placeholder; an Entity-bearing component layout cannot be
    /// resolved (for example <c>LayoutKind.Auto</c>); or the frame exceeds
    /// <see cref="FrameDelta.MaxFrameBytes"/> or <see cref="FrameDelta.MaxOpsPerFrame"/>.
    /// </exception>
    public FrameDelta Snapshot()
    {
        var delta = new FrameDelta();
        SnapshotInto(delta);
        return delta;
    }

    /// <summary>
    /// Writes the current snapshot into an existing <see cref="FrameDelta"/>,
    /// reusing its internal buffer. After warmup (buffer sized), repeated
    /// calls are zero-allocation.
    /// </summary>
    /// <remarks>
    /// Same output, validation and exceptions as <see cref="Snapshot"/>. A frame
    /// that exceeds <see cref="FrameDelta.MaxFrameBytes"/> or
    /// <see cref="FrameDelta.MaxOpsPerFrame"/> leaves <paramref name="target"/>
    /// empty; every other rejection leaves it unchanged. The caller must not
    /// mutate <paramref name="target"/> concurrently.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException">Same conditions as <see cref="Snapshot"/>.</exception>
    public void SnapshotInto(FrameDelta target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ThrowIfStaleFrame();
        PrepareStores();

        // Entity-reference / layout rejection is flag-driven: the record path
        // flags component values or explicit endpoints that may need checking;
        // the scan runs only for flagged frames, before the target is touched.
        PreflightEntityReferences();

        // Each FrameDelta write checks the whole operation against the frame
        // budget before writing a byte. Emission touches neither the World nor
        // the recorded frame, so an over-budget frame only has to empty target.
        target.Clear();
        target.EnsureCapacity(GetSnapshotCapacityHint());
        try
        {
            EmitPrepared(target);
        }
        catch
        {
            target.Clear();
            throw;
        }
        _pendingReplay = true;
    }

    // ── Replay ───────────────────────────────────────────────────────

    /// <summary>
    /// Replays a <see cref="FrameDelta"/> into the underlying <see cref="World"/>.
    /// </summary>
    /// <param name="delta">The delta to replay.</param>
    /// <param name="resolveSlots">When <c>true</c>, resolves all tracked
    /// <see cref="EntitySlot"/>s using the placeholder map produced by this
    /// replay. Pass <c>true</c> only for your own delta, the delta whose
    /// placeholders you registered via <c>Track</c>.</param>
    /// <remarks>
    /// In a lockstep setup, replay all peer deltas with
    /// <paramref name="resolveSlots"/> = <c>false</c> (the default), and
    /// replay your own delta with <c>true</c>.
    /// </remarks>
    public void Replay(FrameDelta delta, bool resolveSlots = false)
    {
        ArgumentNullException.ThrowIfNull(delta);
        _world.ReplayCore(delta);

        if (resolveSlots)
            ResolveTrackedSlotsFromReplay();
    }

    private void EmitPrepared(FrameDelta delta)
    {
        // Same phase order as ApplyPrepared: Create — Ops — Destroy.
        EmitPendingEntities(delta);

        foreach (var store in _stores)
        {
            if (store?.HasCommands == true)
                store.EmitToDelta(delta);
        }

        for (var i = 0; i < _destroyCount; i++)
            delta.AddDestroy(_destroyEntities[i]);
    }

    private int GetSnapshotCapacityHint()
    {
        // An estimate, not a bound: the delta still grows on demand. Pending
        // creates cost about 16 bytes per Reserve+Create header and 3 per
        // component header on top of their values; a Destroy about 6.
        long estimate = _batchBufLen + 16L * _pendingBatchCount + 3L * _batchCompTotal + 6L * _destroyCount;
        foreach (var store in _stores)
        {
            if (store?.HasCommands != true)
                continue;

            estimate += store.ComponentDeltaCapacityHint;
            if (estimate >= FrameDelta.MaxFrameBytes)
                return FrameDelta.MaxFrameBytes;
        }

        return (int)estimate;
    }

    private void PrepareComponentStoresForConsume(bool buildSetLocationCache)
    {
        var hasStoreCommands = false;
        foreach (var store in _stores)
        {
            if (store is null)
                continue;

            hasStoreCommands |= store.PrepareForConsume(_world, buildSetLocationCache);
        }
        _hasStoreCommands = hasStoreCommands;
    }

    /// <summary>
    /// Prunes stale component commands before consumption. Every consume entry
    /// (Validate, Submit, Snapshot, SnapshotInto) calls it first; Replay does not
    /// read the recorded frame.
    /// </summary>
    private void PrepareStores(bool buildSetLocationCache = false)
    {
        if (buildSetLocationCache)
            buildSetLocationCache = CanReuseSetLocationCache();
        PrepareComponentStoresForConsume(buildSetLocationCache);
        if (!HasAnyCommands())
            _frameTimeline = 0;
    }

    private bool CanReuseSetLocationCache()
    {
        // A Set-only component store never migrates rows. If any store contains
        // Add/Remove, applying that earlier store can move entities before a
        // later store consumes its cached rows, so row reuse is disabled globally.
        foreach (var store in _stores)
        {
            if (store?.HasStructuralCommands == true)
                return false;
        }

        return true;
    }

    private void ApplyPrepared()
    {
        // Match EmitPrepared: Create — Ops — Destroy.
        MaterializePendingBatches();

        foreach (var store in _stores)
        {
            if (store?.HasCommands == true)
                store.ApplyToWorld(_world);
        }

        for (var i = 0; i < _destroyCount; i++)
            _world.DestroyIfAlive(_destroyEntities[i]);
    }
}
