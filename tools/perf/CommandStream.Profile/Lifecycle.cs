using System.Runtime.InteropServices;
using MiniArch;
using MiniArch.Core;

namespace CommandStreamProfile;

// Separate from --matrix: pathological cancellation frames must not dominate a general score.
internal sealed class Lifecycle : IScenario
{
    internal static readonly string[] Names = ["empty", "typed", "batch", "move", "move-multi", "move-wide",
        "move-stream", "move-stream-groups", "move-stream-shuffle",
        "churn", "prefix", "suffix", "cancel-1024", "cancel-4096"];

    [StructLayout(LayoutKind.Sequential, Size = 512)]
    private struct Wide { public int Value; }

    public string Name { get; }
    public string Description => Name;
    public World World { get; } = new();
    public int LiveCount => World.EntityCount;
    public long Checksum => BitConverter.ToInt64(World.Checksum());
    public FrameDelta? Delta { get; }
    private readonly Entity[] _entities;
    private readonly Entity[]? _removeOrder;
    private readonly CommandStream _stream;
    private readonly World? _replica;
    private readonly CommandStream? _receiver;
    private readonly int _cancel;
    private readonly int _first;
    private bool _adding = true;
    private bool _populated;

    // A very slow baseline needs tiny blocks on cancel waves. Exercise the
    // same paths on a throwaway world first so even fast builds have time to
    // tier up. Never change the measured world's initial state or frame count.
    internal static void Prime(string name)
    {
        if (name is not ("cancel-1024" or "cancel-4096" or "prefix" or "suffix")) return;
        using var small = new Lifecycle(name, 256);
        for (var i = 0; i < 8192; i++) small.RunTick();
    }

    public Lifecycle(string name, int? size = null)
    {
        Name = name;
        _stream = new(World);
        var n = size ?? (name switch { "cancel-1024" => 1024, "move-wide" => 8192, _ => 4096 });
        _entities = new Entity[n];
        if (name.StartsWith("move", StringComparison.Ordinal))
        {
            for (var i = 0; i < n; i++)
            {
                var p = new Position { X = i };
                _entities[i] = name switch
                {
                    "move-wide" => World.Create(p, new Wide { Value = i }),
                    "move-stream-groups" when i >= n / 2 => World.Create(p, new Health(), new TagA()),
                    "move-multi" when (i & 1) != 0 => World.Create(p, new Health(), new TagA()),
                    _ => World.Create(p, new Health())
                };
            }
            if (name is "move-multi" or "move-wide") new Random(41).Shuffle(_entities);
            // Reusing one permutation on both ticks would become physical order.
            if (name == "move-stream-shuffle")
            {
                _removeOrder = (Entity[])_entities.Clone();
                new Random(41).Shuffle(_removeOrder);
            }
        }
        else if (name is not ("empty" or "typed" or "batch"))
        {
            _replica = new();
            _receiver = new(_replica);
            Delta = new();
            _cancel = name switch { "churn" => 0, "prefix" or "suffix" => n / 10, _ => n };
            _first = name == "suffix" ? n - _cancel : 0;
        }
    }

    // The four phase slots are record / submit / snapshot / replay. For direct
    // lifecycles the first two are create / destroy; direct moves use only slot 1.
    public (long, long, long, long) RunTick()
    {
        var start = PhaseTimer.Start();
        if (Delta is not null)
        {
            if (_populated)
            {
                for (var i = 0; i < _first; i++) _stream.Destroy(_entities[i]);
                for (var i = _first + _cancel; i < _entities.Length; i++) _stream.Destroy(_entities[i]);
            }
            _populated = true;
            for (var i = 0; i < _entities.Length; i++) _entities[i] = _stream.Create();
            for (var i = _first; i < _first + _cancel; i++) _stream.Destroy(_entities[i]);
            var recorded = PhaseTimer.Start();
            _stream.SnapshotInto(Delta);
            var sent = PhaseTimer.Start();
            _stream.Submit();
            var applied = PhaseTimer.Start();
            _receiver!.Replay(Delta);
            return (PhaseTimer.ElapsedNs(start, recorded), PhaseTimer.ElapsedNs(sent, applied),
                PhaseTimer.ElapsedNs(recorded, sent), PhaseTimer.ElapsedNs(applied, PhaseTimer.Start()));
        }

        if (Name is "empty" or "typed" or "batch")
        {
            if (Name == "empty")
                for (var i = 0; i < _entities.Length; i++) _entities[i] = World.CreateEmpty();
            else
                for (var i = 0; i < _entities.Length; i++) _entities[i] = World.Create(new Position { X = i }, new Health());
            var created = PhaseTimer.Start();
            if (Name == "batch") World.Destroy(_entities);
            else foreach (var e in _entities) World.Destroy(e);
            return (PhaseTimer.ElapsedNs(start, created), PhaseTimer.ElapsedNs(created, PhaseTimer.Start()), 0, 0);
        }

        var add = _adding;
        _adding = !add;
        if (Name is "move-stream" or "move-stream-groups" or "move-stream-shuffle")
        {
            if (add) foreach (var e in _entities) _stream.Add(e, new Velocity { X = e.Id });
            else foreach (var e in _removeOrder ?? _entities) _stream.Remove<Velocity>(e);
            var recorded = PhaseTimer.Start();
            _stream.Submit();
            return (PhaseTimer.ElapsedNs(start, recorded), PhaseTimer.ElapsedNs(recorded, PhaseTimer.Start()), 0, 0);
        }
        if (add) foreach (var e in _entities) World.Add(e, new Velocity { X = e.Id });
        else foreach (var e in _entities) World.Remove<Velocity>(e);
        return (PhaseTimer.ElapsedNs(start, PhaseTimer.Start()), 0, 0, 0);
    }

    internal void CheckReplica()
    {
        if (_replica != null && (!World.Checksum().SequenceEqual(_replica.Checksum()) ||
            !World.CanonicalChecksum().SequenceEqual(_replica.CanonicalChecksum())))
            throw new InvalidOperationException($"{Name}: Submit and Replay diverged");
    }

    public void Dispose()
    {
        World.Dispose();
        _replica?.Dispose();
    }
}
