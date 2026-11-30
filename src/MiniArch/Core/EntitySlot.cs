namespace MiniArch.Core;

/// <summary>
/// A tracked entity handle that auto-updates when a deferred placeholder is resolved.
/// </summary>
/// <remarks>
/// <para>
/// Obtain an EntitySlot via <see cref="CommandStream.Track"/>. The <see cref="Value"/>
/// property returns the placeholder entity before resolution and the real entity after
/// <see cref="CommandStream.Submit"/>, or after
/// <see cref="CommandStream.Replay(FrameDelta, bool)"/> with <c>resolveSlots: true</c> on the
/// same stream's own delta (the one its last <see cref="CommandStream.Snapshot()"/> +
/// <see cref="CommandStream.Clear()"/> produced). Replay with <c>resolveSlots: false</c>
/// leaves the slot unresolved. Every stream numbers its placeholders from 0, so
/// <c>resolveSlots: true</c> on a peer's delta binds the slot to the peer's entity.
/// </para>
/// <para>
/// <b>EntitySlot cannot be stored in ECS components</b> (it contains reference types and
/// is not <c>unmanaged</c>). Store <see cref="Entity"/> (via <c>slot.Value</c>) in
/// component fields instead; Entity fields inside components are resolved
/// automatically on Submit/Replay.
/// </para>
/// </remarks>
public readonly struct EntitySlot
{
    /// <summary>
    /// Internal mutable state shared between all copies of an <see cref="EntitySlot"/>.
    /// One instance is allocated per <see cref="CommandStream.Track"/> call on a placeholder entity.
    /// </summary>
    internal sealed class Slot
    {
        /// <summary>The current entity value: placeholder before resolution, real after.</summary>
        internal Entity Entity;

        /// <summary>Linked-list pointer for registration in <c>_trackedBySeq</c>. Nulled after resolution.</summary>
        internal Slot? Next;
    }

    private readonly Entity _entity;
    private readonly Slot? _slot;

    /// <summary>Creates an EntitySlot wrapping an inline real entity (non-deferred mode).</summary>
    internal EntitySlot(Entity entity)
    {
        _entity = entity;
        _slot = null;
    }

    /// <summary>Creates an EntitySlot wrapping a mutable Slot (deferred mode).</summary>
    internal EntitySlot(Slot slot)
    {
        _entity = default;
        _slot = slot;
    }

    /// <summary>
    /// The current entity. Returns the placeholder before resolution,
    /// the real entity after Submit or an own-delta <c>Replay(delta, resolveSlots: true)</c>.
    /// </summary>
    public Entity Value => _slot is not null ? _slot.Entity : _entity;

    /// <summary>
    /// Implicit conversion to <see cref="Entity"/>. Returns the current value
    /// of <see cref="Value"/> —placeholder before resolution, real entity after.
    /// </summary>
    /// <remarks>
    /// This allows passing an <see cref="EntitySlot"/> directly to any method
    /// that accepts <see cref="Entity"/> (e.g. <see cref="CommandStream.Add{T}"/>,
    /// <see cref="CommandStream.Set{T}"/>, <see cref="CommandStream.Destroy"/>).
    /// The conversion always returns the best-known entity at call time.
    /// </remarks>
    public static implicit operator Entity(EntitySlot slot) => slot.Value;
}
