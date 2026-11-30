namespace MiniArch.Core;

/// <summary>
/// Opaque value lease over a captured world state for <b>in-memory rollback
/// only</b>. Obtain via <see cref="World.CaptureState"/>, restore via
/// <see cref="World.RestoreState"/>. After restore the backing payload is
/// recycled for the next capture, achieving <b>zero allocation in steady
/// state</b>.
/// <para/>
/// Designed for GGPO-style frame rollback (60fps save/restore cycles).
/// <b>NOT</b> for persistence or cross-process use:
/// it contains raw internal arrays (<c>EntityRecord[]</c> and archetype pointers)
/// that are tied to the current process memory layout.
/// <para/>
/// For persistence or networking, use <see cref="WorldSnapshot"/>
/// (<c>WorldSnapshot.Save</c> / <c>WorldSnapshot.Load</c>) instead, which
/// encodes to a versioned byte stream suitable for file/network transfer.
/// For checksums, use <see cref="World.Checksum"/> or <see cref="World.CanonicalChecksum"/>.
/// </summary>
/// <remarks>
/// <b>Lifecycle contract:</b>
/// <list type="bullet">
/// <item>A snapshot returned by <see cref="World.CaptureState"/> is owned by
/// the caller until passed to <see cref="World.RestoreState"/> or released
/// through <see cref="Dispose"/>.</item>
/// <item>After <see cref="World.RestoreState"/>, <see cref="IsRecycled"/>
/// becomes <c>true</c> and the backing payload is returned to the world's pool.
/// A subsequent <c>RestoreState</c> throws <see cref="InvalidOperationException"/>;
/// <see cref="Dispose"/> remains an idempotent no-op.</item>
/// <item>Multiple snapshots may be live simultaneously, supporting GGPO
/// rollback windows deeper than 1 frame (capture N frames ahead, restore
/// them out of order on misprediction).</item>
/// </list>
/// Correct usage:
/// <code>
/// // Frame loop (zero GC after warmup):
/// var rollback = world.CaptureState();
/// // ... simulate and optionally detect misprediction ...
/// world.RestoreState(rollback);
/// // ... re-simulate with corrected inputs ...
/// </code>
/// Multi-frame rollback window:
/// <code>
/// // Capture several frames ahead (GGPO-style depth &gt; 1):
/// var ring = new WorldStateSnapshot[WindowDepth];
/// for (int i = 0; i &lt; WindowDepth; i++)
/// {
///     ring[i] = world.CaptureState();
///     SimulateOneFrame();
/// }
/// // On misprediction at frame k, restore that frame and re-simulate forward:
/// world.RestoreState(ring[k]);
/// // Release any checkpoints that were not restored before replacing them:
/// ring[other].Dispose();
/// </code>
/// Incorrect usage (use WorldSnapshot instead):
/// <code>
/// // DON'T: serialize a WorldStateSnapshot to bytes
/// // DON'T: send it over the network
/// // DON'T: save it to a replay file
/// // DON'T: call RestoreState twice on the same handle
/// // DON'T: overwrite an unconsumed handle without disposing it
/// </code>
/// </remarks>
public readonly struct WorldStateSnapshot : IDisposable
{
    private readonly WorldStateSnapshotPayload? _payload;
    private readonly ulong _generation;

    internal WorldStateSnapshot(WorldStateSnapshotPayload payload, ulong generation)
    {
        _payload = payload;
        _generation = generation;
    }

    /// <summary>
    /// Gets whether this snapshot lease has been restored or is otherwise no
    /// longer valid. The value remains <c>true</c> if its pooled payload is
    /// later reused by another <see cref="World.CaptureState"/> call.
    /// </summary>
    public bool IsRecycled =>
        !TryGetLivePayload(out var payload) || payload.SourceWorld is not { IsDisposed: false };

    /// <summary>
    /// Releases this snapshot without restoring its captured state. Disposing
    /// an already restored, disposed, or stale copy has no effect.
    /// </summary>
    /// <remarks>
    /// Call this when evicting an unconsumed snapshot from a rollback window.
    /// The pooled payload can then be reused by a later capture.
    /// </remarks>
    public void Dispose()
    {
        if (TryGetLivePayload(out var payload) && payload.SourceWorld is { } world)
            world.ReleaseStateSnapshot(this);
    }

    internal WorldStateSnapshotPayload Payload =>
        _payload ?? throw new InvalidOperationException("The default snapshot has no payload.");

    internal bool TryGetLivePayload(out WorldStateSnapshotPayload payload)
    {
        if (_payload is null || _payload.Generation != _generation)
        {
            payload = null!;
            return false;
        }

        payload = _payload;
        return true;
    }
}

internal sealed class WorldStateSnapshotPayload
{
    internal EntityRecord[] Records = [];
    internal int EntitySlotCount;

    internal int[] FreeIds = [];
    internal int FreeIdCount;

    internal ArchetypeBackupEntry[] ArchetypeBackups = [];
    internal int ArchetypeBackupCount;

    // A lease is live while its generation equals this value. Starting and
    // ending a lease both advance it, so a released lease never matches again.
    internal ulong Generation;
    internal World? SourceWorld;

    internal ulong BeginLease()
    {
        AdvanceGeneration();
        return Generation;
    }

    internal void EndLease()
    {
        AdvanceGeneration();
        EntitySlotCount = 0;
        FreeIdCount = 0;
        ArchetypeBackupCount = 0;
        SourceWorld = null;
    }

    // Generation 0 is never issued.
    private void AdvanceGeneration()
    {
        Generation = unchecked(Generation + 1);
        if (Generation == 0)
            Generation = 1;
    }

    internal void ReleaseStorage()
    {
        Records = [];
        FreeIds = [];
        ArchetypeBackups = [];
    }

    /// <summary>
    /// Returns <paramref name="buffer"/> when it holds at least
    /// <paramref name="required"/> elements; otherwise a new array of at least
    /// twice its length (<see cref="ArrayGrowth.NextLength"/>). Old contents are
    /// dropped, not copied: every caller overwrites the used range. Doubling
    /// keeps a pooled buffer from being reallocated on every capture while the
    /// world slowly grows.
    /// </summary>
    internal static T[] GrowDiscarding<T>(T[]? buffer, int required) =>
        buffer is not null && buffer.Length >= required
            ? buffer
            : new T[ArrayGrowth.NextLength(buffer?.Length ?? 0, required, 0)];
}

/// <summary>
/// Packed copy of one archetype's live rows: entities in row order, then each
/// column's rows back to back at <see cref="ColumnByteOffsets"/>. Rows at or
/// past the archetype's count are dead and are neither captured nor restored,
/// so the copy scales with live rows rather than archetype capacity, and the
/// same format serves flat and chunked storage.
/// </summary>
internal struct ArchetypeBackupEntry
{
    public Archetype Archetype;
    public int Count;
    public Entity[] Entities;
    public byte[] Data;
    public int[] ColumnByteOffsets;

    public void CaptureFrom(Archetype arch)
    {
        Archetype = arch;
        Count = arch.EntityCount;
        if (Count == 0)
            return;

        // A pooled entry always backs the same archetype (see World.CaptureState),
        // so its column count never changes after the first capture.
        var columnCount = arch.Signature.Count;
        if (ColumnByteOffsets is null || ColumnByteOffsets.Length != columnCount)
            ColumnByteOffsets = new int[columnCount];

        var totalBytes = arch.ComputePackedBackupLayout(Count, ColumnByteOffsets);
        Entities = WorldStateSnapshotPayload.GrowDiscarding(Entities, Count);
        Data = WorldStateSnapshotPayload.GrowDiscarding(Data, totalBytes);
        arch.CopyToPackedBackup(Entities, Data, ColumnByteOffsets);
    }

    /// <summary>
    /// Restores the captured rows. The caller has already reset every
    /// archetype to empty, so an entry captured empty has nothing to do.
    /// </summary>
    public readonly void RestoreTo()
    {
        if (Count == 0)
            return;

        Archetype.RestorePackedBackup(Entities, Data, ColumnByteOffsets, Count);
    }
}
