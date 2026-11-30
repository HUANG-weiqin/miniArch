// In MiniArch.Core so tests that use Archetype see the helper without another using.
namespace MiniArch.Core;

/// <summary>
/// Test-only views of archetype storage that production code reads chunk by chunk.
/// </summary>
internal static class ArchetypeTestExtensions
{
    /// <summary>
    /// Every live entity in row order, copied out of the archetype's chunks.
    /// </summary>
    public static ReadOnlySpan<Entity> GetEntities(this Archetype archetype)
    {
        var entities = new Entity[archetype.EntityCount];
        var row = 0;
        for (var chunk = 0; chunk < archetype.ChunkCount; chunk++)
        {
            var chunkEntities = archetype.GetChunkEntities(chunk);
            chunkEntities.CopyTo(entities.AsSpan(row));
            row += chunkEntities.Length;
        }
        return entities;
    }
}
