namespace MiniArch.Core;

internal sealed partial class Archetype
{
    internal void ForceChunkedForTesting()
    {
        if (!IsChunked)
            PromoteToChunked();
    }

    internal void AddSegmentForTesting() => GrowChunked(1);
}
