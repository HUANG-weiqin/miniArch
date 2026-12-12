using System.Diagnostics;
using System.Runtime.InteropServices;

using MiniArch;
using MiniArch.Core;

// Measures World.CaptureState / RestoreState, the per-frame cost of GGPO-style
// rollback. Times are min-of-N to damp machine noise; allocation is exact and
// gated: every scenario must be allocation-free after warmup.
internal static partial class Program
{
    private const int Repetitions = 7;

    private static int Main(string[] args)
    {
        if (args.Contains("--scale"))
            return ScaleMode.Run(args);

        Console.WriteLine("RollbackState.Perf — CaptureState/RestoreState (min of {0} runs)", Repetitions);
        Console.WriteLine();
        Console.WriteLine("{0,-44} {1,8} {2,12} {3,18} {4,10}",
            "scenario", "live", "capture us", "capture+restore us", "B/frame");

        var failed = false;
        failed |= !Report("steady 1k (3 archetypes)", BuildSteady(1_000));
        failed |= !Report("steady 100k (3 archetypes)", BuildSteady(100_000));
        failed |= !Report("1k live, flat archetype peaked at 60k", BuildPeaked(1_000, 60_000));
        failed |= !Report("1k live, chunked archetype peaked at 400k", BuildPeaked(1_000, 400_000));
        failed |= !Report("archetype toggles empty every frame", BuildToggling(), ToggleFrame);
        failed |= !ReportReplay("rollback + placeholder Replay (64 creates)", 64);

        Console.WriteLine();
        Console.WriteLine(failed ? "FAIL: steady-state allocation detected." : "OK: all scenarios allocation-free.");
        return failed ? 1 : 0;
    }

    private static World BuildSteady(int count)
    {
        var world = new World();
        for (var i = 0; i < count; i++)
        {
            switch (i % 3)
            {
                case 0: world.Create(new Position(i, i)); break;
                case 1: world.Create(new Position(i, i), new Velocity(1, 1)); break;
                default: world.Create(new Position(i, i), new Velocity(1, 1), new Health(i)); break;
            }
        }
        return world;
    }

    // Archetype capacity never shrinks: grow one archetype to `peak`, then
    // destroy down to `live`. The slot table also keeps `peak` slots.
    private static World BuildPeaked(int live, int peak)
    {
        var world = new World();
        var entities = new Entity[peak];
        for (var i = 0; i < peak; i++)
            entities[i] = world.Create(new Position(i, i), new Velocity(1, 1), new Health(i));
        world.Destroy(entities.AsSpan(live));
        return world;
    }

    private static Entity s_toggled;

    private static World BuildToggling()
    {
        var world = new World();
        s_toggled = world.Create(new Position(0, 0));
        for (var i = 0; i < 300; i++)
        {
            world.Create(new Position(i, i), new Velocity(1, 1));
            world.Create(new Position(i, i), new Velocity(1, 1), new Health(i));
        }
        return world;
    }

    private static void ToggleFrame(World world)
    {
        if (world.IsAlive(s_toggled))
            world.Destroy(s_toggled);
        else
            s_toggled = world.Create(new Position(1, 1));
    }

    private static bool Report(string name, World world, Action<World>? beforeCapture = null)
    {
        var iterations = world.EntityCapacity >= 50_000 ? 200 : 4_000;

        void Frame(bool restore)
        {
            beforeCapture?.Invoke(world);
            var snapshot = world.CaptureState();
            if (restore) world.RestoreState(snapshot);
            else snapshot.Dispose();
        }

        for (var i = 0; i < 64; i++) { Frame(false); Frame(true); }

        var capture = MinMicros(iterations, () => Frame(false));
        var both = MinMicros(iterations, () => Frame(true));
        var bytes = AllocatedPerFrame(iterations, () => Frame(true));
        Print(name, world.EntityCount, capture, both, bytes);
        world.Dispose();
        return bytes == 0;
    }

    private static bool ReportReplay(string name, int creates)
    {
        using var source = new World();
        var recorder = new CommandStream(source, deferredEntities: true);
        for (var i = 0; i < creates; i++)
            recorder.Add(recorder.Create(), new Position(i, i));
        var delta = recorder.Snapshot();
        recorder.Clear();

        var replica = BuildSteady(1_000);
        var replayer = new CommandStream(replica);

        void Frame()
        {
            var snapshot = replica.CaptureState();
            replayer.Replay(delta);
            replica.RestoreState(snapshot);
        }

        for (var i = 0; i < 64; i++) Frame();
        var both = MinMicros(4_000, Frame);
        var bytes = AllocatedPerFrame(4_000, Frame);
        Print(name, replica.EntityCount, double.NaN, both, bytes);
        replica.Dispose();
        return bytes == 0;
    }

    private static double MinMicros(int iterations, Action frame)
    {
        var best = double.MaxValue;
        for (var rep = 0; rep < Repetitions; rep++)
        {
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++) frame();
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1000.0 / iterations);
        }
        return best;
    }

    private static double AllocatedPerFrame(int iterations, Action frame)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++) frame();
        return (double)(GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    }

    private static void Print(string name, int live, double capture, double both, double bytes) =>
        Console.WriteLine("{0,-44} {1,8} {2,12} {3,18:F1} {4,10:F1}",
            name, live, double.IsNaN(capture) ? "-" : capture.ToString("F1"), both, bytes);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Position(float X, float Y);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Velocity(float X, float Y);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Health(int Value);
}
