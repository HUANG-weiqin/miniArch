using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using MiniArch;
using MiniArch.Core;

// Run the same Release binary against both runtimes. Only compare timings if
// the two checksums and both complete file digests agree for every case.
internal static class ChecksumMatrix
{
    private readonly record struct Position(int X, int Y);
    private readonly record struct Velocity(int X, int Y);
    private readonly record struct Health(int Value);
    private readonly record struct Mixed(int Z, bool B, long A, byte C);
    [InlineArray(32)] private struct Wide { internal int First; }

    internal static int Run()
    {
#if DEBUG
        throw new InvalidOperationException("Build the benchmark in Release.");
#else
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine("case,slots,live,operation,us,B/call,digest");
        // Exercise all paths before measuring, including the slow fallback codec.
        Measure("ordered", 10_000, 32, prime: true);
        Measure("shuffled", 10_000, 12, prime: true);
        Measure("mixed-layout", 10_000, 12, prime: true);
        Measure("shuffled", 32, 4096, prime: true);
        Measure("ordered", 10_000, 32, prime: true);
        Measure("tiny", 32, 512);
        Measure("ordered", 10_000, 12);
        Measure("shuffled", 10_000, 6);
        Measure("mixed-layout", 10_000, 8);
        Measure("sparse", 100_000, 8);
        Measure("wide", 20_000, 2);
        Measure("multi", 100_000, 1);
        return 0;
#endif
    }

    private static void Measure(string name, int slots, int repeats, bool prime = false)
    {
        using var world = new World();
        if (name is "shuffled" or "multi")
        {
            var ids = new Entity[slots];
            for (var i = 0; i < slots; i++) ids[i] = world.CreateEmpty();
            new Random(42).Shuffle(ids);
            world.Destroy(ids);
        }
        for (var i = 0; i < slots; i++)
        {
            var p = new Position(i, -i);
            var v = new Velocity(i % 11, i * 7);
            if (name == "mixed-layout") world.Create(p, new Mixed(i, i % 2 == 0, -i, (byte)i));
            else if (name == "wide")
            {
                Wide wide = default;
                wide[i % 32] = i;
                world.Create(p, wide);
            }
            else if (name == "multi" && i % 4 == 0) world.Create(p, v);
            else world.Create(p, v, new Health(i));
        }
        if (name == "sparse")
            for (var i = slots - 1; i >= slots / 100; i--) world.Destroy(new Entity(i, 1));

        using var stream = new MemoryStream();
        void Save() { stream.SetLength(0); WorldSnapshot.Save(stream, world); }
        void Checkpoint() { stream.SetLength(0); WorldSnapshot.SaveCheckpoint(stream, world); }
        Save();
        var payload = stream.ToArray().AsMemory(0, (int)stream.Length - 4);
        var canonical = SHA256.HashData(payload.Span);
        if (!canonical.AsSpan().SequenceEqual(world.CanonicalChecksum()))
            throw new InvalidOperationException("v5 payload and canonical checksum disagree.");

        Report("Checksum", () => world.Checksum(), world.Checksum());
        Report("Canonical", () => world.CanonicalChecksum(), canonical);
        Report("Save", Save, SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        Checkpoint();
        Report("Checkpoint", Checkpoint, SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        Report("SHA256-v5", () => SHA256.HashData(payload.Span), canonical);

        void Report(string operation, Action run, byte[] digest)
        {
            for (var i = 0; i < repeats * 5; i++) run();
            if (prime) return;
            Span<long> ticks = stackalloc long[9];
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var b = 0; b < ticks.Length; b++)
            {
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < repeats; i++) run();
                ticks[b] = Stopwatch.GetTimestamp() - start;
            }
            var bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)(ticks.Length * repeats);
            ticks.Sort();
            var us = ticks[ticks.Length / 2] * 1e6 / Stopwatch.Frequency / repeats;
            Console.WriteLine($"{name},{slots},{world.EntityCount},{operation},{us:F4},{bytes:F1},{Convert.ToHexString(digest)}");
        }
    }
}
