using System.Collections.ObjectModel;

namespace MiniArch.Diagnostics;

/// <summary>
/// Full state report for a single entity. Returned by <see cref="EntityDump.Describe"/>.
/// </summary>
public readonly struct EntityReport
{
    /// <summary>Whether the entity is currently alive.</summary>
    public bool IsAlive { get; }

    /// <summary>The entity's ID (slot index).</summary>
    public int Id { get; }

    /// <summary>The entity's version (incremented on destroy/recycle).</summary>
    public int Version { get; }

    /// <summary>
    /// The entity's components in archetype column order, which names its
    /// archetype. Empty when the entity is dead.
    /// </summary>
    public ReadOnlyCollection<ComponentInfo> Components { get; }

    internal EntityReport(bool isAlive, int id, int version, IList<ComponentInfo> components)
    {
        IsAlive = isAlive;
        Id = id;
        Version = version;
        Components = new ReadOnlyCollection<ComponentInfo>(components);
    }

    /// <summary>
    /// Returns a human-readable multi-line dump of the entity state.
    /// Component values are shown as hex bytes; use <see cref="System.Runtime.InteropServices.MemoryMarshal"/>
    /// to reinterpret where the type is known.
    /// </summary>
    public override string ToString()
    {
        if (!IsAlive)
            return $"Entity #{Id} (v{Version}) — DEAD";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Entity #{Id} (v{Version}) — ALIVE");
        if (Components.Count > 0)
        {
            sb.AppendLine("  Components:");
            foreach (var c in Components)
            {
                var hex = BitConverter.ToString(c.RawBytes).Replace("-", " ");
                sb.AppendLine($"    {c.Type.Name} ({c.SizeBytes} B): {hex}");
            }
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>Single component value on an entity.</summary>
public readonly struct ComponentInfo
{
    private readonly byte[] _rawBytes;

    /// <summary>The component type.</summary>
    public Type Type { get; }

    /// <summary>Size in bytes.</summary>
    public int SizeBytes => _rawBytes.Length;

    /// <summary>Defensive copy of the component bytes.</summary>
    public byte[] RawBytes => (byte[])_rawBytes.Clone();

    internal ComponentInfo(Type type, byte[] rawBytes)
    {
        Type = type;
        _rawBytes = rawBytes;
    }
}
