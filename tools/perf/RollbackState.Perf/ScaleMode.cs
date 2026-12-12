using System.Diagnostics;
using System.Runtime.InteropServices;

using MiniArch;
using MiniArch.Core;

// `--scale`: Capture/Restore cost at 100k-500k entities on three real-ish loads.
// Public API only. MEASURED = timed / byte-compared on the real World.
// EST = arithmetic on layout (an input, not a result); no speedup is inferred.
// 8/16-way replay is LockstepFrame.Perf's job, not this mode's.
internal static partial class Program
{
    private static class ScaleMode
    {
        private const int Iterations = 10;      // operations per timed rep
        private const int PageBytes = 4096;
        private const int EstRecordBytes = 16;  // EntityRecord (internal): ref + 2 ints
        private const int EstFreeIdBytes = 4;

        private sealed class State(World world, int slots, Entity[] entities, bool sparse)
        {
            public readonly World World = world;
            public readonly int Slots = slots;      // slot table size = peak entities ever created
            public readonly Entity[] Entities = entities;
            public readonly bool Sparse = sparse;
            public readonly Query MoveQuery = world.Query(new QueryDescription().With<Position>().With<Velocity>());
            public int Frame;
            public uint Rng = 12345;

            public void RunFrame()
            {
                Frame++;
                if (Sparse) SparseFrame(this); else MoveFrame(this);
            }
        }

        public static int Run(string[] args)
        {
            int[] sizes = [100_000, 500_000];
            int window = 8, reps = 5, dirtyFrames = 4;
            try
            {
                for (var i = 0; i < args.Length; i++)
                {
                    switch (args[i])
                    {
                        case "--scale": break;
                        case "--sizes": sizes = args[++i].Split(',').Select(int.Parse).ToArray(); break;
                        case "--window": window = int.Parse(args[++i]); break;
                        case "--reps": reps = int.Parse(args[++i]); break;
                        case "--dirty-frames": dirtyFrames = int.Parse(args[++i]); break;
                        default: throw new ArgumentException($"unknown argument '{args[i]}'");
                    }
                }
                if (sizes.Length == 0 || sizes.Any(n => n < 50)) throw new ArgumentException("--sizes must be >= 50 each");
                if (window < 1 || reps < 1 || dirtyFrames < 1) throw new ArgumentException("--window/--reps/--dirty-frames must be >= 1");
            }
            catch (Exception e) when (e is ArgumentException or FormatException or IndexOutOfRangeException or OverflowException)
            {
                Console.Error.WriteLine("RollbackState.Perf --scale [--sizes 100000,500000] [--window 8] [--reps 5] [--dirty-frames 4]");
                Console.Error.WriteLine("error: " + e.Message);
                return 2;
            }

            Console.WriteLine("RollbackState.Perf --scale  window {0}, min of {1} reps x {2} ops, dirty over {3} frames", window, reps, Iterations, dirtyFrames);
            Console.WriteLine("EST inputs: EntityRecord {0} B, free id {1} B, row bytes = live column bytes.", EstRecordBytes, EstFreeIdBytes);
            (string Name, Func<int, State> Build)[] scenarios =
            [
                ("move-all: every entity Position += Velocity", n => Build(n, n, false)),
                ("sparse-write: 0.1% Health writes + 2 destroy + 2 create per frame", n => Build(n, n, true)),
                ("high-watermark: slots peaked at N, N/50 alive, all alive move", n => Build(n, Math.Max(1, n / 50), false)),
            ];
            foreach (var n in sizes)
            {
                Console.WriteLine();
                Console.WriteLine("==== N = {0:N0} ====", n);
                foreach (var (name, build) in scenarios)
                    Report(name, build(n), window, reps, dirtyFrames);
            }
            return 0;
        }

        // Creates `peak` PVH entities, then destroys down to `live`.
        private static State Build(int peak, int live, bool sparse)
        {
            var world = new World();
            var all = new Entity[peak];
            for (var i = 0; i < peak; i++)
                all[i] = world.Create(new Position(i, i), new Velocity(0.5f, 0.25f), new Health(i));
            world.Destroy(all.AsSpan(live));
            return new State(world, peak, all[..live], sparse);
        }

        private static void MoveFrame(State s)
        {
            foreach (var chunk in s.MoveQuery.GetChunks())
            {
                var p = chunk.GetSpan<Position>();
                var v = chunk.GetSpan<Velocity>();
                for (var i = 0; i < p.Length; i++)
                    p[i] = new Position(p[i].X + v[i].X, p[i].Y + v[i].Y);
            }
        }

        private static void SparseFrame(State s)
        {
            var n = s.Entities.Length;
            uint Next() { s.Rng = s.Rng * 1664525u + 1013904223u; return (s.Rng >> 8) % (uint)n; }
            for (var j = 0; j < n / 1000; j++)
                s.World.Set(s.Entities[Next()], new Health(s.Frame * 31 + j));
            for (var j = 0; j < 2; j++)
            {
                var idx = (int)Next();
                s.World.Destroy(s.Entities[idx]);
                s.Entities[idx] = s.World.Create(new Position(idx, idx), new Velocity(0.5f, 0.25f), new Health(s.Frame));
            }
        }

        private static void Report(string name, State s, int window, int reps, int dirtyFrames)
        {
            var world = s.World;
            Console.WriteLine();
            Console.WriteLine("--- {0}", name);

            // Cold window first: the snapshot pool is still empty, one sim frame between captures.
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var mem0 = GC.GetTotalMemory(true);
            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var ring = new WorldStateSnapshot[window];
            for (var i = 0; i < window; i++) { ring[i] = world.CaptureState(); s.RunFrame(); }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            var retained = GC.GetTotalMemory(true) - mem0;
            foreach (var lease in ring) lease.Dispose();

            var image = new ColumnImage();
            image.Take(world);
            var live = world.EntityCount;
            var free = s.Slots - live;
            var estRecords = (long)s.Slots * EstRecordBytes;
            var estFree = (long)free * EstFreeIdBytes;
            Console.WriteLine("  live {0:N0}  slots {1:N0}  free {2:N0}", live, s.Slots, free);
            Console.WriteLine("  EST copy per capture: rows {0} + records {1} + free ids {2} = {3}",
                Mb(image.TotalBytes), Mb(estRecords), Mb(estFree), Mb(image.TotalBytes + estRecords + estFree));
            Console.WriteLine("  MEASURED cold window of {0}: retained {1} ({2} per snapshot), allocated while filling {3}",
                window, Mb(retained), Mb(retained / window), Mb(allocated));

            var capture = MinMicros(reps, () => world.CaptureState().Dispose());
            var both = MinMicros(reps, () => world.RestoreState(world.CaptureState()));
            var sim = MinMicros(reps, s.RunFrame);
            var slot = 0;
            for (var i = 0; i < ring.Length; i++) { ring[i] = world.CaptureState(); s.RunFrame(); }
            var ringFrame = MinMicros(reps, () =>
            {
                ring[slot].Dispose();
                ring[slot] = world.CaptureState();
                slot = (slot + 1) % ring.Length;
                s.RunFrame();
            });
            foreach (var lease in ring) lease.Dispose();
            Console.WriteLine("  MEASURED capture {0:F0} us | capture+restore {1:F0} us | sim frame {2:F0} us | ring frame (capture+evict+sim) {3:F0} us",
                capture, both, sim, ringFrame);

            var dirty = new long[ColumnImage.Count];
            var total = new long[ColumnImage.Count];
            var after = new ColumnImage();
            for (var f = 0; f < dirtyFrames; f++)
            {
                image.Take(world);
                s.RunFrame();
                after.Take(world);
                image.CompareInto(after, dirty, total);
            }
            Console.Write("  MEASURED dirty share of live column bytes ({0} B pages per chunk column, avg of {1} frames):", PageBytes, dirtyFrames);
            for (var col = 0; col < ColumnImage.Count; col++)
                Console.Write("  {0} {1:P1}", ColumnImage.Names[col], (double)dirty[col] / Math.Max(1, total[col]));
            Console.WriteLine("  ALL {0:P1}", (double)dirty.Sum() / Math.Max(1, total.Sum()));

            world.Dispose();
        }

        // Byte copy of every live column, one buffer per (column, chunk).
        private sealed class ColumnImage
        {
            public const int Count = 4;
            public static readonly string[] Names = ["Entity", "Position", "Velocity", "Health"];
            private readonly List<byte[]>[] _chunks = [[], [], [], []];
            public long TotalBytes { get; private set; }

            public void Take(World world)
            {
                TotalBytes = 0;
                for (var col = 0; col < Count; col++)
                {
                    var list = _chunks[col];
                    var query = world.Query(col == 2 ? new QueryDescription().With<Velocity>()
                        : col == 3 ? new QueryDescription().With<Health>() : new QueryDescription().With<Position>());
                    var idx = 0;
                    foreach (var chunk in query.GetChunks())
                    {
                        ReadOnlySpan<byte> bytes = col switch
                        {
                            0 => MemoryMarshal.AsBytes(chunk.GetEntities()),
                            1 => MemoryMarshal.AsBytes((ReadOnlySpan<Position>)chunk.GetSpan<Position>()),
                            2 => MemoryMarshal.AsBytes((ReadOnlySpan<Velocity>)chunk.GetSpan<Velocity>()),
                            _ => MemoryMarshal.AsBytes((ReadOnlySpan<Health>)chunk.GetSpan<Health>()),
                        };
                        if (idx == list.Count) list.Add(new byte[bytes.Length]);
                        else if (list[idx].Length != bytes.Length) list[idx] = new byte[bytes.Length];
                        bytes.CopyTo(list[idx++]);
                        TotalBytes += bytes.Length;
                    }
                    list.RemoveRange(idx, list.Count - idx);
                }
            }

            // Adds the bytes of `after`'s pages that differ from this image (a missing page counts as dirty).
            public void CompareInto(ColumnImage after, long[] dirty, long[] total)
            {
                for (var col = 0; col < Count; col++)
                {
                    for (var k = 0; k < after._chunks[col].Count; k++)
                    {
                        var b = after._chunks[col][k];
                        var a = k < _chunks[col].Count ? _chunks[col][k] : [];
                        total[col] += b.Length;
                        for (var off = 0; off < b.Length; off += PageBytes)
                        {
                            var len = Math.Min(PageBytes, b.Length - off);
                            if (off + len > a.Length || !a.AsSpan(off, len).SequenceEqual(b.AsSpan(off, len)))
                                dirty[col] += len;
                        }
                    }
                }
            }
        }

        private static double MinMicros(int reps, Action action)
        {
            action();
            var best = double.MaxValue;
            for (var rep = 0; rep < reps; rep++)
            {
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < Iterations; i++) action();
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1000.0 / Iterations);
            }
            return best;
        }

        private static string Mb(long bytes) => $"{bytes / 1048576.0:F2} MiB";
    }
}
