using System.Diagnostics;
using System.Runtime.CompilerServices;
using MiniArch;

using MiniEntity = MiniArch.Entity;

namespace FrifloGameScenarios;

/// <summary>
/// Explicit MiniArch-only experiment (<c>--leader-projection [--smoke]</c>), not part of the cross-ECS comparison.
/// Question: when many followers read a few targets, is it cheaper to project the targets once per frame
/// into a reused array (<c>World.Get</c> per target) than to call <c>World.GetRef</c> per follower?
/// Both variants include the same leader update and downstream loop; the projection variant also pays its rebuild.
/// </summary>
public static class LeaderProjection
{
    const int Followers = 20000;
    const int VerifyFrames = 8;
    static readonly int[] TargetCounts = { 20000, 5000, 1000, 100, 10 };
    static readonly string[] Distributions = { "modulo", "shuffled", "skewed" };

    public static void Run(bool smoke)
    {
        int rounds = smoke ? 2 : 9;
        int blockMs = smoke ? 30 : 150;
        Console.WriteLine("=== Leader projection vs per-follower GetRef (MiniArch only) ===");
        Console.WriteLine($"followers={Followers}, rounds={rounds} (interleaved ABAB), block={blockMs}ms, median ns/frame; frame = follow read + leader update + leader downstream");
        Console.WriteLine($"{"dist",-9} | {"targets",7} | {"reuse",6} | {"GetRef ns",10} | {"Proj ns",10} | {"speedup",7} | {"GetRef B/f",10} | {"Proj B/f",9} | verified");
        Console.WriteLine(new string('-', 98));

        bool allOk = true;
        foreach (var dist in Distributions)
        {
            foreach (var targets in TargetCounts)
            {
                using var setup = new Setup(targets, dist);
                bool ok = setup.Verify(VerifyFrames);
                allOk &= ok;

                // Warmup (JIT + tier-up), discarded.
                var discard = new Totals();
                for (int i = 0; i < 3; i++)
                {
                    MeasureBlock(setup, useProjection: false, blockMs, ref discard);
                    MeasureBlock(setup, useProjection: true, blockMs, ref discard);
                }

                var refNs = new double[rounds];
                var projNs = new double[rounds];
                var refTotals = new Totals();
                var projTotals = new Totals();
                for (int r = 0; r < rounds; r++)
                {
                    refNs[r] = MeasureBlock(setup, useProjection: false, blockMs, ref refTotals);
                    projNs[r] = MeasureBlock(setup, useProjection: true, blockMs, ref projTotals);
                }

                double refMedian = Median(refNs);
                double projMedian = Median(projNs);
                Console.WriteLine(
                    $"{dist,-9} | {targets,7} | {Followers / targets,5}x | {refMedian,10:F0} | {projMedian,10:F0} | " +
                    $"{refMedian / projMedian,6:F2}x | {refTotals.BytesPerFrame,10:F2} | {projTotals.BytesPerFrame,9:F2} | {(ok ? "ok" : "MISMATCH")}");
            }
        }

        Console.WriteLine(allOk
            ? $"Projection matched the GetRef reference for the first {VerifyFrames} updated frames of each configuration."
            : "FAILED: projection result differs from GetRef.");
        if (!allOk)
            Environment.ExitCode = 1;
    }

    struct Totals
    {
        public long Bytes;
        public long Frames;
        public readonly double BytesPerFrame => (double)Bytes / Frames;
    }

    static double MeasureBlock(Setup setup, bool useProjection, int blockMs, ref Totals totals)
    {
        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        long limit = start + blockMs * Stopwatch.Frequency / 1000;
        long now;
        long frames = 0;
        do
        {
            if (useProjection)
                setup.FrameProj();
            else
                setup.FrameRef();
            frames++;
            now = Stopwatch.GetTimestamp();
        }
        while (now < limit);

        totals.Bytes += GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        totals.Frames += frames;
        return (now - start) * 1e9 / Stopwatch.Frequency / frames;
    }

    static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }

    sealed class Setup : IDisposable
    {
        public static long Sink;

        readonly World _world = new();
        readonly MiniEntity[] _leaders;
        readonly Position[] _projection;
        readonly Query _followers;
        readonly Query _movers;

        public Setup(int targets, string distribution)
        {
            _leaders = new MiniEntity[targets];
            _projection = new Position[targets];
            for (int i = 0; i < targets; i++)
                _leaders[i] = _world.Create(new Position(i * 10, i * 10), new Velocity(1, 1));

            var rng = new Random(12345);
            var leaderOf = new int[Followers];
            for (int i = 0; i < Followers; i++)
            {
                leaderOf[i] = distribution == "skewed"
                    ? (int)(targets * Math.Pow(rng.NextDouble(), 3))
                    : i % targets;
            }
            if (distribution == "shuffled")
                rng.Shuffle(leaderOf);

            for (int i = 0; i < Followers; i++)
                _world.Create(new Position(i, i + 1), new LeaderIdx(leaderOf[i]));

            _followers = _world.Query(new QueryDescription().With<Position>().With<LeaderIdx>());
            _movers = _world.Query(new QueryDescription().With<Position>().With<Velocity>());
        }

        public void Dispose() => _world.Dispose();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public long FollowRef()
        {
            long sum = 0;
            foreach (var chunk in _followers.GetChunks())
            {
                var pos = chunk.GetSpan<Position>();
                var idx = chunk.GetSpan<LeaderIdx>();
                for (int i = 0; i < pos.Length; i++)
                {
                    ref var leader = ref _world.GetRef<Position>(_leaders[idx[i].Value]);
                    sum += pos[i].X + leader.X + pos[i].Y + leader.Y;
                }
            }
            return sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public long FollowProj()
        {
            // Rebuild every frame.
            for (int k = 0; k < _leaders.Length; k++)
                _projection[k] = _world.Get<Position>(_leaders[k]);

            long sum = 0;
            foreach (var chunk in _followers.GetChunks())
            {
                var pos = chunk.GetSpan<Position>();
                var idx = chunk.GetSpan<LeaderIdx>();
                for (int i = 0; i < pos.Length; i++)
                {
                    var leader = _projection[idx[i].Value];
                    sum += pos[i].X + leader.X + pos[i].Y + leader.Y;
                }
            }
            return sum;
        }

        // Moves the targets (a stale projection would diverge) and reads them downstream; identical for both variants.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public long UpdateLeaders()
        {
            long sum = 0;
            foreach (var chunk in _movers.GetChunks())
            {
                var pos = chunk.GetSpan<Position>();
                var vel = chunk.GetSpan<Velocity>();
                for (int i = 0; i < pos.Length; i++)
                {
                    pos[i].X += vel[i].VX;
                    pos[i].Y += vel[i].VY;
                    sum += pos[i].X + vel[i].VX;
                }
            }
            return sum;
        }

        public void FrameRef() => Sink += FollowRef() + UpdateLeaders();

        public void FrameProj() => Sink += FollowProj() + UpdateLeaders();

        public bool Verify(int frames)
        {
            for (int f = 0; f < frames; f++)
            {
                if (FollowRef() != FollowProj())
                    return false;
                UpdateLeaders();
            }
            return true;
        }
    }
}
