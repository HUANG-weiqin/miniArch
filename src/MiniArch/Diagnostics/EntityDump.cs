using MiniArch.Core;

namespace MiniArch.Diagnostics;

/// <summary>
/// Inspects a single entity's full state: alive status, version and
/// component values.
/// </summary>
public static class EntityDump
{
    /// <summary>
    /// Produces a full state report for <paramref name="entity"/> in <paramref name="world"/>.
    /// </summary>
    public static EntityReport Describe(World world, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(world);
        world.AssertNotDisposed();

        var id = entity.Id;
        if (!world.TryGetLocation(entity, out var record))
        {
            // Dead or stale handle: report the slot's current version when the
            // slot exists, otherwise the handle's own version.
            var records = world.EntityRecords;
            var slotVersion = (uint)id < (uint)records.Length ? records[id].Version : entity.Version;
            return new EntityReport(false, id, slotVersion, Array.Empty<ComponentInfo>());
        }

        var version = record.Version;
        var arch = record.Archetype!;
        var row = record.RowIndex;
        var components = new List<ComponentInfo>();
        var types = arch.ComponentTypes;
        for (var col = 0; col < types.Count; col++)
            components.Add(new ComponentInfo(types[col], arch.GetComponentBytes(col, row).ToArray()));

        return new EntityReport(true, id, version, components);
    }
}
