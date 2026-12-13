using System.Diagnostics;
using System.Globalization;

using MiniArch;
using MiniArch.Core;

// LockstepFrame.Perf: steady-state cost of ONE local peer's frame in an N-host
// placeholder lockstep match, plus rollback + catch-up.
//
// Timed frame: Record, Snapshot (SnapshotInto), Clear, Wire (AsSpan copied into one
// reused buffer: local send + one recv per remote), Deserialize + Validate (remote
// only), Replay (all H deltas, host order), System (chunk/span update), Verify
// (Checksum every --checksum-every frames), Capture (evict + CaptureState).
// Excluded (harness time printed separately): setup, warmup, target planning, and
// the remote hosts' record + SnapshotInto + Clear. Remote hosts are extra
// CommandStreams on the same world, each owning entities with Id % hosts == host.
//
// Rollback of depth d: RestoreState(F-d) + replay of d recorded frames (Replay +
// System + Capture; history is already validated). Convergence, checked outside the
// timer: Checksum AND CanonicalChecksum equal the values taken at frame F.
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--checksums"]) return ChecksumMatrix.Run();
        Options o;
        try { o = Options.Parse(args); }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        if (o.Help)
        {
            Options.PrintHelp();
            return 0;
        }
#if DEBUG
        Console.WriteLine("WARNING: Debug build. Numbers are meaningless; use -c Release.");
#endif
        Console.WriteLine("LockstepFrame.Perf entities=[{0}] hosts=[{1}] frames={2} warmup={3} rollback=[{4}] trials={5} checksum-every={6}",
            string.Join(",", o.Entities), string.Join(",", o.Hosts), o.Frames, o.Warmup,
            string.Join(",", o.Rollback), o.Trials, o.ChecksumEvery);
        Console.WriteLine("Frame time = local peer only; setup, warmup, planning and remote simulation are excluded.");
        var ok = true;
        foreach (var entities in o.Entities)
        {
            foreach (var hosts in o.Hosts)
            {
                try
                {
                    using var scenario = new Scenario(o, entities, hosts);
                    ok &= scenario.Run();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("FAIL entities={0} hosts={1}: {2}", entities, hosts, ex);
                    ok = false;
                }
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        Console.WriteLine(ok ? "OK: all rollback trials converged." : "FAIL: rollback divergence or scenario error.");
        return ok ? 0 : 1;
    }

    private struct Position { public int X, Y; public Position(int x, int y) { X = x; Y = y; } }
    private struct Velocity { public int X, Y; public Velocity(int x, int y) { X = x; Y = y; } }
    private struct Health { public int Value; public Health(int v) { Value = v; } }
    private struct Buff { public int Value; public Buff(int v) { Value = v; } }

    private sealed class Options
    {
        public int[] Entities = [10_000, 100_000, 500_000];
        public int[] Hosts = [4];
        public int Frames = 200;
        public int Warmup = 40;
        public int[] Rollback = [8, 16];
        public int Trials = 7;
        public int ChecksumEvery = 1;
        public bool Help;

        public static void PrintHelp() => Console.WriteLine("""
            dotnet run -c Release --project tools/perf/LockstepFrame.Perf -- [options]
              --entities a,b,c   16..2000000 (default 10000,100000,500000)   --hosts a,b  1..64 (default 4)
              --frames N         1..100000 (default 200)   --warmup N  1..100000 (default 40, raised to maxRollback+2)
              --rollback a,b|off depths 1..64 (default 8,16)   --trials N  1..1000 (default 7)
              --checksum-every N 1..1000 (default 1)   --smoke  2000 entities, 2 hosts, 20 frames, 2 trials
              --checksums  separate fixed-work checksum and snapshot matrix (CSV)
            Per frame: ~0.2% of entities created=destroyed and Buff added/removed, 2% Set.
            Memory: (maxRollback+1) snapshots of ~44 B/entity (500k, depth 16: ~357 MiB) plus the world.
            """);

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{name} needs a value");
                switch (name)
                {
                    case "--help" or "-h": o.Help = true; break;
                    case "--smoke": o.Entities = [2_000]; o.Hosts = [2]; o.Frames = 20; o.Warmup = 20; o.Trials = 2; break;
                    case "--entities": o.Entities = List(name, Value(), 16, 2_000_000); break;
                    case "--hosts": o.Hosts = List(name, Value(), 1, 64); break;
                    case "--frames": o.Frames = Int(name, Value(), 1, 100_000); break;
                    case "--warmup": o.Warmup = Int(name, Value(), 1, 100_000); break;
                    case "--rollback": o.Rollback = Value() is "off" ? [] : List(name, args[i], 1, 64); break;
                    case "--trials": o.Trials = Int(name, Value(), 1, 1000); break;
                    case "--checksum-every": o.ChecksumEvery = Int(name, Value(), 1, 1000); break;
                    default: throw new ArgumentException($"Unknown option {name}");
                }
            }
            o.Warmup = Math.Max(o.Warmup, (o.Rollback.Length == 0 ? 0 : o.Rollback.Max()) + 2);
            return o;
        }

        private static int Int(string name, string s, int min, int max) =>
            int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max
                ? v : throw new ArgumentException($"{name}: '{s}' is not an integer in {min}..{max}");

        private static int[] List(string name, string s, int min, int max) =>
            s.Split(',').Select(x => Int(name, x, min, max)).ToArray();
    }

    private enum Stage { Record, Snapshot, Clear, Wire, Deserialize, Validate, Replay, System, Verify, Capture, Count }

    private sealed class Scenario : IDisposable
    {
        private const int StageCount = (int)Stage.Count;
        private const int SetPermille = 20;
        private const int ChurnPermille = 2;

        private readonly Options _o;
        private readonly int _entities, _hosts, _ring, _setsPerHost, _churnPerHost;
        private readonly World _world;
        private readonly CommandStream _local;
        private readonly CommandStream?[] _remote;     // index = host, [0] unused
        private readonly FrameDelta[] _remoteSim;      // remote deltas before "arrival"
        private readonly FrameDelta[][] _history;      // [frame % ring][host]; host 0 = local delta, others = received
        private readonly WorldStateSnapshot[] _snaps;  // [frame % ring] = state after that frame
        private byte[] _wire = new byte[1 << 16];
        private readonly List<Entity>[] _plain;        // per host partition: alive without Buff
        private readonly List<Entity>[] _buffed;       // per host partition: alive with Buff
        private readonly Query _plainQuery, _buffedQuery, _systemQuery;
        private int _frame;
        private int _localBytes, _remoteBytes;
        private long _harnessTicks, _lapT, _lapA;
        private readonly long[] _lapTicks = new long[StageCount];
        private readonly long[] _lapAlloc = new long[StageCount];

        public Scenario(Options o, int entities, int hosts)
        {
            _o = o;
            _entities = entities;
            _hosts = hosts;
            _ring = (o.Rollback.Length == 0 ? 0 : o.Rollback.Max()) + 1;
            _setsPerHost = Math.Max(1, entities * SetPermille / 1000 / hosts);
            _churnPerHost = Math.Max(1, entities * ChurnPermille / 1000 / hosts);
            _world = new World(entityCapacity: entities + entities / 4 + 1024);
            for (var i = 0; i < entities; i++)
                _world.Create(new Position(i, i * 3), new Velocity(i % 7 - 3, i % 5 - 2), new Health(i & 1023));

            _local = new CommandStream(_world, deferredEntities: true);
            _remote = new CommandStream?[hosts];
            _remoteSim = new FrameDelta[hosts];
            for (var h = 1; h < hosts; h++)
            {
                _remote[h] = new CommandStream(_world, deferredEntities: true);
                _remoteSim[h] = new FrameDelta();
            }
            _history = new FrameDelta[_ring][];
            for (var i = 0; i < _ring; i++)
            {
                _history[i] = new FrameDelta[hosts];
                for (var h = 0; h < hosts; h++) _history[i][h] = new FrameDelta();
            }
            _snaps = new WorldStateSnapshot[_ring];
            _plain = new List<Entity>[hosts];
            _buffed = new List<Entity>[hosts];
            for (var h = 0; h < hosts; h++) { _plain[h] = []; _buffed[h] = []; }
            _plainQuery = _world.Query(new QueryDescription().With<Position>().Without<Buff>());
            _buffedQuery = _world.Query(new QueryDescription().With<Position>().With<Buff>());
            _systemQuery = _world.Query(new QueryDescription().With<Position>().With<Velocity>().With<Health>());
        }

        public void Dispose()
        {
            foreach (var snap in _snaps) snap.Dispose(); // default / consumed leases: no-op
            _world.Dispose();
        }

        public bool Run()
        {
            Console.WriteLine();
            Console.WriteLine("== entities={0} hosts={1}: per host/frame set={2} create=destroy=add=remove<={3}; ring={4} ==",
                _entities, _hosts, _setsPerHost, _churnPerHost, _ring);
            for (var i = 0; i < _o.Warmup; i++) Step();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var frames = _o.Frames;
            var total = new long[frames];
            var stageTicks = new long[StageCount][];
            for (var s = 0; s < StageCount; s++) stageTicks[s] = new long[frames];
            var stageAlloc = new long[StageCount];
            long localBytes = 0, remoteBytes = 0;
            _harnessTicks = 0;
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            for (var i = 0; i < frames; i++)
            {
                Step();
                for (var s = 0; s < StageCount; s++)
                {
                    stageTicks[s][i] = _lapTicks[s];
                    stageAlloc[s] += _lapAlloc[s];
                    total[i] += _lapTicks[s];
                }
                localBytes += _localBytes;
                remoteBytes += _remoteBytes;
            }
            int gen0 = GC.CollectionCount(0) - gc0, gen1 = GC.CollectionCount(1) - gc1, gen2 = GC.CollectionCount(2) - gc2;
            var us = 1e6 / Stopwatch.Frequency;
            var mean = Mean(total);
            Console.WriteLine("steady frame ({0} frames): p50 {1:F0} us  p99 {2:F0} us  mean {3:F0} us  max {4:F0} us",
                frames, Percentile(total, 0.5) * us, Percentile(total, 0.99) * us, mean * us, total.Max() * us);
            Console.WriteLine("{0,-12} {1,10} {2,10} {3,10} {4,8} {5,10}", "stage", "mean us", "p50 us", "p99 us", "share", "alloc B/f");
            for (var s = 0; s < StageCount; s++)
            {
                var m = Mean(stageTicks[s]);
                Console.WriteLine("{0,-12} {1,10:F1} {2,10:F1} {3,10:F1} {4,7:F1}% {5,10:F1}", (Stage)s, m * us,
                    Percentile(stageTicks[s], 0.5) * us, Percentile(stageTicks[s], 0.99) * us, 100.0 * m / mean,
                    (double)stageAlloc[s] / frames);
            }
            Console.WriteLine("bytes/frame: local send {0:F0}, remote recv {1:F0} ({2} remote) | alloc {3:F0} B/frame | GC 0/1/2 {4}/{5}/{6} | live {7}",
                (double)localBytes / frames, (double)remoteBytes / frames, _hosts - 1, (double)stageAlloc.Sum() / frames,
                gen0, gen1, gen2, _world.EntityCount);
            Console.WriteLine("excluded harness {0:F0} us/frame | process peak working set {1} MB",
                _harnessTicks * us / frames, Process.GetCurrentProcess().PeakWorkingSet64 >> 20);
            var ok = true;
            foreach (var depth in _o.Rollback) ok &= RollbackTrials(depth);
            return ok;
        }

        private void Step()
        {
            _frame++;
            var idx = _frame % _ring;
            var slot = _history[idx];
            var h0 = Stopwatch.GetTimestamp();
            BuildPlan();
            for (var h = 1; h < _hosts; h++)
            {
                RecordHost(_remote[h]!, h);
                _remote[h]!.SnapshotInto(_remoteSim[h]);
                _remote[h]!.Clear();
            }
            _harnessTicks += Stopwatch.GetTimestamp() - h0;
            Array.Clear(_lapTicks);
            Array.Clear(_lapAlloc);
            _lapT = Stopwatch.GetTimestamp();
            _lapA = GC.GetAllocatedBytesForCurrentThread();
            RecordHost(_local, 0);
            Lap(Stage.Record);
            _local.SnapshotInto(slot[0]);
            Lap(Stage.Snapshot);
            _local.Clear();
            Lap(Stage.Clear);
            _localBytes = SendCopy(slot[0]);
            _remoteBytes = 0;
            Lap(Stage.Wire);
            for (var h = 1; h < _hosts; h++)
            {
                var len = SendCopy(_remoteSim[h]);
                _remoteBytes += len;
                Lap(Stage.Wire);
                slot[h].Deserialize(new ReadOnlySpan<byte>(_wire, 0, len));
                Lap(Stage.Deserialize);
                slot[h].Validate();
                Lap(Stage.Validate);
            }
            ReplayFrame(slot);
            Lap(Stage.Replay);
            RunSystem();
            Lap(Stage.System);
            if (_frame % _o.ChecksumEvery == 0)
            {
                _ = _world.Checksum(); // a real peer would broadcast and compare it
                Lap(Stage.Verify);
            }
            _snaps[idx].Dispose(); // evicted state of frame - ring; default lease: no-op
            _snaps[idx] = _world.CaptureState();
            Lap(Stage.Capture);
        }
        private int SendCopy(FrameDelta delta)
        {
            var span = delta.AsSpan();
            if (_wire.Length < span.Length) _wire = new byte[Math.Max(span.Length, _wire.Length * 2)];
            span.CopyTo(_wire);
            return span.Length;
        }

        private void ReplayFrame(FrameDelta[] slot)
        {
            foreach (var delta in slot) _local.Replay(delta); // host order 0..H-1
        }

        private void Lap(Stage stage)
        {
            var t = Stopwatch.GetTimestamp();
            var a = GC.GetAllocatedBytesForCurrentThread();
            _lapTicks[(int)stage] += t - _lapT;
            _lapAlloc[(int)stage] += a - _lapA;
            _lapT = Stopwatch.GetTimestamp();
            _lapA = GC.GetAllocatedBytesForCurrentThread();
        }

        private void RunSystem()
        {
            foreach (var chunk in _systemQuery.GetChunks())
            {
                var pos = chunk.GetSpan<Position>();
                var vel = chunk.GetSpan<Velocity>();
                var hp = chunk.GetSpan<Health>();
                for (var i = 0; i < pos.Length; i++)
                {
                    pos[i].X = (pos[i].X + vel[i].X) & 0xFFFFF;
                    pos[i].Y = (pos[i].Y + vel[i].Y) & 0xFFFFF;
                    hp[i].Value = (hp[i].Value * 5 + 1) & 0xFFFF;
                }
            }
        }

        private void BuildPlan()
        {
            for (var h = 0; h < _hosts; h++) { _plain[h].Clear(); _buffed[h].Clear(); }
            Partition(_plainQuery, _plain);
            Partition(_buffedQuery, _buffed);

            void Partition(Query query, List<Entity>[] lists)
            {
                foreach (var chunk in query.GetChunks())
                    foreach (var e in chunk.GetEntities())
                        lists[(uint)e.Id % (uint)_hosts].Add(e);
            }
        }

        // Host h touches only Id % hosts == h, with disjoint targets per op class, so
        // every strict Set/Add/Remove stays valid after earlier hosts' deltas replay.
        // creates == destroys keeps the population steady.
        private void RecordHost(CommandStream s, int h)
        {
            var plain = _plain[h];
            var buffed = _buffed[h];
            var seed = Mix(_frame, h, 0);
            var churn = Math.Min(_churnPerHost, plain.Count / 8);
            var sets = Math.Min(_setsPerHost, plain.Count / 2);
            var removes = Math.Min(churn, buffed.Count);

            for (var i = 0; i < churn; i++)
            {
                var v = Mix(seed, i, 1);
                var e = s.Create();
                s.Add(e, new Position(v & 0xFFFF, (v >> 8) & 0xFFFF));
                s.Add(e, new Velocity((v >> 4) % 7 - 3, (v >> 12) % 5 - 2));
                s.Add(e, new Health(v & 1023));
            }

            var start = plain.Count == 0 ? 0 : Mix(seed, 2, 2) % plain.Count;
            var k = 0;
            for (var i = 0; i < sets; i++, k++)
            {
                var e = plain[(start + k) % plain.Count];
                var v = Mix(seed, i, 3);
                if ((i & 1) == 0) s.Set(e, new Velocity(v % 7 - 3, (v >> 8) % 5 - 2));
                else s.Set(e, new Health(v & 1023));
            }
            for (var i = 0; i < churn; i++, k++)
                s.Add(plain[(start + k) % plain.Count], new Buff(Mix(seed, i, 4) & 255));

            var bstart = buffed.Count == 0 ? 0 : Mix(seed, 5, 5) % buffed.Count;
            for (var i = 0; i < removes; i++)
                s.Remove<Buff>(buffed[(bstart + i) % buffed.Count]);

            for (var i = 0; i < churn; i++, k++)
                s.Destroy(plain[(start + k) % plain.Count]);
        }

        private static int Mix(int a, int b, int c)
        {
            unchecked
            {
                var x = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)c * 0xC2B2AE3Du;
                x ^= x >> 15; x *= 0x2C1B3C6Du; x ^= x >> 12; x *= 0x297A2D39u; x ^= x >> 15;
                return (int)(x & 0x7FFFFFFF);
            }
        }

        private bool SameState(byte[] checksum, byte[] canonical) =>
            _world.Checksum().AsSpan().SequenceEqual(checksum) && _world.CanonicalChecksum().AsSpan().SequenceEqual(canonical);

        private bool RollbackTrials(int depth)
        {
            var us = 1e6 / Stopwatch.Frequency;
            var restore = new long[_o.Trials];
            var catchup = new long[_o.Trials];
            var total = new long[_o.Trials];
            long alloc = 0;
            var ok = true;
            var f = _frame;
            var target = f - depth;
            var checksum = _world.Checksum();
            var canonical = _world.CanonicalChecksum();

            for (var trial = -1; trial < _o.Trials; trial++) // trial -1: untimed warm trial
            {
                var tIdx = target % _ring;
                var a0 = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                _world.RestoreState(_snaps[tIdx]);
                var t1 = Stopwatch.GetTimestamp();
                var a1 = GC.GetAllocatedBytesForCurrentThread();

                _snaps[tIdx] = _world.CaptureState(); // keep the checkpoint for the next trial; not timed
                var a2 = GC.GetAllocatedBytesForCurrentThread();
                var t2 = Stopwatch.GetTimestamp();
                for (var g = target + 1; g <= f; g++)
                {
                    var idx = g % _ring;
                    ReplayFrame(_history[idx]);
                    RunSystem();
                    _snaps[idx].Dispose();
                    _snaps[idx] = _world.CaptureState();
                }
                var t3 = Stopwatch.GetTimestamp();
                var a3 = GC.GetAllocatedBytesForCurrentThread();

                ok &= SameState(checksum, canonical); // outside the timer
                if (trial < 0) continue;
                restore[trial] = t1 - t0;
                catchup[trial] = t3 - t2;
                total[trial] = restore[trial] + catchup[trial];
                alloc += (a1 - a0) + (a3 - a2);
            }

            Console.WriteLine("rollback {0,2}: restore p50 {1:F0} us | catch-up {0} frames p50 {2:F0} us ({3:F0} us/frame) | total p50 {4:F0} us p99 {5:F0} us | alloc {6:F0} B/trial | {7}",
                depth, Percentile(restore, 0.5) * us, Percentile(catchup, 0.5) * us, Percentile(catchup, 0.5) * us / depth,
                Percentile(total, 0.5) * us, Percentile(total, 0.99) * us, (double)alloc / _o.Trials,
                ok ? "converged (Checksum + CanonicalChecksum)" : "DIVERGED");
            return ok;
        }
    }

    private static double Percentile(long[] values, double p)
    {
        var sorted = (long[])values.Clone();
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    private static double Mean(long[] values) => values.Sum() / (double)values.Length;
}
