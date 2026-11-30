using System.Reflection;
using MiniArch.Core;

namespace MiniArchTests.Core;

// The Submit resolve map and the Replay placeholder map are pooled and keep
// their peak length. A frame must reset and read only the prefix it uses, or
// one spawn wave makes every later frame pay a peak-sized fill.
public sealed class PlaceholderMapReuseTests
{
    private const int Peak = 4096;

    private static readonly FieldInfo ResolveMapPoolField =
        typeof(CommandStream).GetField("_resolveMapPool", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly FieldInfo ReplayMapCountField =
        typeof(World).GetField("_replayMapCount", BindingFlags.NonPublic | BindingFlags.Instance)!;

    // BUG: ResolveDeferredCreates filled the whole pooled map on every Submit.
    [Fact]
    public void BUG_submit_after_a_spawn_wave_resets_only_the_frame_prefix()
    {
        using var world = new World();
        var stream = new CommandStream(world, deferredEntities: true);
        for (var i = 0; i < Peak; i++) stream.Create();
        Assert.True(stream.Submit());

        var pool = (Entity[])ResolveMapPoolField.GetValue(stream)!;
        Assert.True(pool.Length >= Peak);
        var marker = new Entity(123, 456);
        pool[^1] = marker;

        var slot = stream.Track(stream.Create());
        Assert.True(stream.Submit());

        Assert.Same(pool, ResolveMapPoolField.GetValue(stream));
        Assert.Equal(marker, pool[^1]);
        Assert.True(world.IsAlive(slot.Value));
        Assert.Equal(Peak + 1, world.EntityCount);
    }

    // BUG: EnsurePlaceholderMap filled the rest of the pooled map and published
    // its peak length as the replay map count.
    [Fact]
    public void BUG_replay_after_a_spawn_wave_maps_only_the_frame_prefix()
    {
        var peak = PlaceholderDelta(Peak);
        var one = PlaceholderDelta(1);

        using var peer = new World();
        var replayer = new CommandStream(peer);
        replayer.Replay(peak);
        replayer.Replay(one);

        Assert.Equal(1, (int)ReplayMapCountField.GetValue(peer)!);
        Assert.Equal(Peak + 1, peer.EntityCount);
    }

    private static FrameDelta PlaceholderDelta(int creates)
    {
        using var source = new World();
        var recorder = new CommandStream(source, deferredEntities: true);
        for (var i = 0; i < creates; i++) recorder.Create();
        return recorder.Snapshot();
    }
}
