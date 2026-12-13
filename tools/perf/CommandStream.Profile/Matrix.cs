using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using MiniArch;
using MiniArch.Core;

namespace CommandStreamProfile;

// Fixed work (including warmup) for cross-build A/B. The profiler's time-based
// loop and process-random HashCode cannot compare final state across processes.
internal static class Matrix
{
    public static void Run(string[] args, bool lifecycle)
    {
#if DEBUG
        throw new InvalidOperationException("Build the benchmark in Release.");
#else
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var cases = Registry.All.Concat(new[] { "set-three", "tiny", "mixed", "clone", "relay" }
            .Select(name => (Name: name, Factory: (Func<IScenario>)(() => new Extra(name)))));
        if (lifecycle)
            cases = Lifecycle.Names.Select(name => (Name: name, Factory: (Func<IScenario>)(() => new Lifecycle(name))));
        if (args.Length != 0)
            cases = [cases.Single(c => c.Name == args.Single())];
        var lastPhase = lifecycle ? "replay" : "clear";
        Console.WriteLine($"case,frames,us,record,submit,snapshot,{lastPhase},B/frame,gen0,live,checksum,canonical,wire");
        foreach (var (name, factory) in cases)
        {
            if (lifecycle) Lifecycle.Prime(name);
            using var scenario = factory();
            var frames = name switch
            {
                "cancel-4096" => 2,
                "move-wide" => 32,
                "cancel-1024" or "prefix" or "suffix" => 12,
                "tiny" => 24000,
                "existing-add-remove" or "set-three" => 64,
                "snapshot-only" => 1024,
                "create-small4" or "create-duplicates" or "create-destroy" or "clone" => 512,
                _ => 192
            };
            if (lifecycle) scenario.RunTick(); // establish the steady population
            var live = scenario.World.EntityCount;
            for (var i = 0; i < 12 * frames; i++) scenario.RunTick();
            var samples = new (double total, double record, double submit, double snapshot, double clear)[11];
            var gc = GC.CollectionCount(0);
            var alloc = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < samples.Length; i++)
            {
                long r = 0, s = 0, w = 0, c = 0;
                var start = Stopwatch.GetTimestamp();
                for (var j = 0; j < frames; j++)
                {
                    var tick = scenario.RunTick();
                    r += tick.recordNs; s += tick.submitNs; w += tick.snapshotNs; c += tick.clearNs;
                }
                var elapsed = Stopwatch.GetTimestamp() - start;
                var scale = 1e-3 / frames;
                samples[i] = (elapsed * 1e6 / Stopwatch.Frequency / frames, r * scale, s * scale, w * scale, c * scale);
            }
            alloc = GC.GetAllocatedBytesForCurrentThread() - alloc;
            gc = GC.CollectionCount(0) - gc;
            if (live != scenario.World.EntityCount) throw new InvalidOperationException($"{name} drifted");
            if (scenario is Lifecycle life) life.CheckReplica();
            Array.Sort(samples);
            var m = samples[samples.Length / 2]; // phase times from the median wall-clock block
            var wire = scenario.Delta is { } d ? Convert.ToHexString(SHA256.HashData(d.AsSpan())) : "-";
            Console.WriteLine($"{name},{frames},{m.total:F5},{m.record:F5},{m.submit:F5},{m.snapshot:F5},{m.clear:F5}," +
                $"{(double)alloc / (frames * samples.Length):F3},{gc},{live},{Convert.ToHexString(scenario.World.Checksum())}," +
                $"{Convert.ToHexString(scenario.World.CanonicalChecksum())},{wire}");
        }
#endif
    }

    private readonly record struct Link(Entity Target);

    private sealed class Extra : IScenario
    {
        public string Name { get; }
        public string Description => Name;
        public World World { get; } = new();
        public int LiveCount => World.EntityCount;
        public long Checksum => BitConverter.ToInt64(World.Checksum());
        public FrameDelta? Delta { get; }
        private readonly Entity[] _actors;
        private readonly Entity[] _pool;
        private readonly CommandStream _stream;
        private int _tick;

        public Extra(string name)
        {
            Name = name;
            Delta = name == "relay" ? new() : null;
            _actors = new Entity[name == "tiny" ? 10 : 10_000];
            _pool = new Entity[name == "tiny" ? 10 : 512];
            _stream = new CommandStream(World, deferredEntities: Delta != null);
            for (var i = 0; i < _actors.Length; i++)
                _actors[i] = World.Create(new Position(), new Velocity(), new Health());
            for (var i = 0; i < _pool.Length; i++)
                _pool[i] = World.Create(new Position(), new Velocity());
        }

        public (long, long, long, long) RunTick()
        {
            var t = ++_tick;
            var start = PhaseTimer.Start();
            switch (Name)
            {
                case "set-three":
                    foreach (var e in _actors)
                    {
                        _stream.Set(e, new Position { X = t, Y = e.Id });
                        _stream.Set(e, new Velocity { X = e.Id, Y = -t });
                        _stream.Set(e, new Health { Value = t });
                    }
                    break;
                case "clone":
                    for (var i = 0; i < _pool.Length; i++)
                    {
                        var copy = _stream.Clone(_actors[i]);
                        _stream.Set(copy, new Health { Value = t });
                        _stream.Destroy(_pool[i]);
                        _pool[i] = copy;
                    }
                    break;
                case "relay":
                    var leader = _stream.Create();
                    for (var i = 0; i < _pool.Length; i++)
                    {
                        var e = _stream.Create();
                        _stream.Add(e, new Position { X = t, Y = i });
                        _stream.Add(e, new Link(leader));
                        _stream.Set(_actors[i], new Health { Value = t });
                    }
                    break;
                default:
                    var tiny = Name == "tiny";
                    for (var i = 0; i < (tiny ? 10 : 4096); i++)
                    {
                        var e = _actors[i];
                        _stream.Set(e, new Position { X = t, Y = i });
                        if (tiny || i >= 256) continue;
                        if ((t & 1) != 0) _stream.Add(e, new TagD());
                        else _stream.Remove<TagD>(e);
                    }
                    for (var i = 0; i < _pool.Length; i++)
                    {
                        _stream.Destroy(_pool[i]);
                        var e = _pool[i] = _stream.Create();
                        _stream.Add(e, new Position { X = t, Y = i });
                        _stream.Add(e, new Velocity { X = i, Y = -t });
                        if (!tiny && (i & 1) == 0) _stream.Add(e, new Health { Value = 100 });
                    }
                    break;
            }
            var recorded = PhaseTimer.Start();
            if (Delta is null)
            {
                _stream.Submit();
                var done = PhaseTimer.Start();
                return (PhaseTimer.ElapsedNs(start, recorded), PhaseTimer.ElapsedNs(recorded, done), 0, 0);
            }
            _stream.SnapshotInto(Delta);
            var emitted = PhaseTimer.Start();
            _stream.Clear();
            var cleared = PhaseTimer.Start();
            return (PhaseTimer.ElapsedNs(start, recorded), 0, PhaseTimer.ElapsedNs(recorded, emitted), PhaseTimer.ElapsedNs(emitted, cleared));
        }

        public void Dispose() => World.Dispose();
    }
}
