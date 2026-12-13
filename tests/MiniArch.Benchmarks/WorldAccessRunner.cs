using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace MiniArchBenchmarks;

// Fixed work for cross-build comparisons: copy the Release directory twice
// and replace only MiniArch.dll. Array controls are not ECS equivalents.
internal static class WorldAccessRunner
{
    private record struct P(int X, int Y);
    private record struct V(int X, int Y);
    private struct A;
    private struct B;
    private struct C;
    private struct D;
    private struct E;
    private struct F;

    internal static void Run()
    {
#if DEBUG
        throw new InvalidOperationException("Use Release for performance comparisons.");
#else
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine("case,operation,entities,chunks,ns,B/pass,result");
        Measure("prime", 1024, 1, 1024);
        Measure("prime", 1024, 64, 1024);
        Measure("prime", 1024, 1, 1024);
        Measure("hot", 4096, 1, 64);
        Measure("flat", 100_000, 1, 3);
        Measure("mixed", 100_000, 64, 3);
        Measure("chunked", 262_144, 1, 1);
        Measure("tiny", 1024, 64, 256);
        Measure("medium", 8192, 64, 32);
        Measure("sparse", 1024, 64, 256, sparse: true);
#endif
    }

    private static void Measure(string name, int count, int groups, int repeats, bool sparse = false)
    {
        using var world = new World(entityCapacity: count);
        var ids = new Entity[count];
        var pos = new P[count];
        var vel = new V[count];
        var slots = new (int Version, int Row)[count];
        for (var i = 0; i < count; i++)
        {
            pos[i] = new P(i, -i);
            vel[i] = new V(i % 11, 3 - i % 7);
            ids[i] = world.Create(vel[i], pos[i]);
            slots[ids[i].Id] = (ids[i].Version, i);
            if (!sparse) Tag(ids[i], i * groups / count);
        }
        if (sparse)
        {
            for (var i = 1; i < groups; i++)
            {
                var e = world.Create(default(V), default(P));
                Tag(e, i);
                world.Destroy(e);
            }
        }
        var query = world.Query(new QueryDescription().With<P>().With<V>());
        var chunks = query.GetChunks().Length;
        var rng = new Random(41);
        if (name is not ("tiny" or "medium" or "sparse"))
        {
            var sum = (long)count * (count - 1) / 2;
            Check("ordered-get", Read, sum);
            rng.Shuffle(ids);
            Check("array-id", () => { long s = 0; foreach (var e in ids) s += pos[e.Id].X; return s; }, sum);
            Check("version-row", () =>
            {
                long s = 0;
                foreach (var e in ids)
                {
                    ref var slot = ref slots[e.Id];
                    if (slot.Version != e.Version) throw new InvalidOperationException();
                    s += pos[slot.Row].X;
                }
                return s;
            }, sum);
            Check("get", Read, sum);
            Check("ref", () => { long s = 0; foreach (var e in ids) s += world.GetRef<P>(e).X; return s; }, sum);
            Check("try", () => { long s = 0; foreach (var e in ids) if (world.TryGet<P>(e, out var p)) s += p.X; return s; }, sum);
            var both = sum + vel.Sum(v => (long)v.Y);
            Check("ref-two", () =>
            {
                long s = 0;
                foreach (var e in ids) s += world.GetRef<P>(e).X + world.GetRef<V>(e).Y;
                return s;
            }, both);
            Check("access-two", () =>
            {
                long s = 0;
                foreach (var e in ids)
                {
                    var a = world.Access(e);
                    s += a.Get<P>().X + a.Get<V>().Y;
                }
                return s;
            }, both);
            Check("set", () => { foreach (var e in ids) world.Set(e, new P(-e.Id, e.Id)); return 0; }, 0);
            for (var i = 0; i < count; i++) pos[i] = new P(-i, i);
        }

        Check("views", () => query.GetChunks().Length, chunks, passes: 4096);
        Check("array-move", () => { Move(pos, vel); return 0; }, 0);
        Check("move", () =>
        {
            foreach (var c in query.GetChunks()) Move(c.GetSpan<P>(), c.GetSpan<V>());
            return 0;
        }, 0);
        foreach (var e in ids)
            if (world.Get<P>(e) != pos[e.Id]) throw new InvalidOperationException($"{name}: position mismatch");

        long Read() { long s = 0; foreach (var e in ids) s += world.Get<P>(e).X; return s; }

        void Tag(Entity e, int bits)
        {
            if ((bits & 1) != 0) world.Add(e, new A());
            if ((bits & 2) != 0) world.Add(e, new B());
            if ((bits & 4) != 0) world.Add(e, new C());
            if ((bits & 8) != 0) world.Add(e, new D());
            if ((bits & 16) != 0) world.Add(e, new E());
            if ((bits & 32) != 0) world.Add(e, new F());
        }

        void Check(string operation, Func<long> run, long expected, int passes = 0)
        {
            var iterations = passes == 0 ? repeats : passes;
            Span<long> ticks = stackalloc long[9];
            for (var i = 0; i < iterations * 5; i++) run();
            long result = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var b = 0; b < ticks.Length; b++)
            {
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < iterations; i++) result += run();
                ticks[b] = Stopwatch.GetTimestamp() - start;
            }
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (result != expected * ticks.Length * iterations) throw new InvalidOperationException(operation);
            if (name == "prime") return;
            ticks.Sort();
            var ns = ticks[ticks.Length / 2] * 1e9 / Stopwatch.Frequency / iterations / (passes == 0 ? count : 1);
            Console.WriteLine($"{name},{operation},{count},{chunks},{ns:F4},{(double)bytes / iterations / ticks.Length:F2},{result}");
        }
    }

    // Both paths call the same loop. Only the ECS path obtains the spans per chunk.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Move(Span<P> p, Span<V> v)
    {
        if (p.Length != v.Length) throw new InvalidOperationException();
        for (var i = 0; i < p.Length; i++)
        {
            ref var dest = ref p[i];
            var speed = v[i];
            dest.X += speed.X;
            dest.Y += speed.Y;
        }
    }
}
