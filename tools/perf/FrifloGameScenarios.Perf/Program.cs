using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Friflo.Engine.ECS;
using MiniArch;

using MiniEntity = MiniArch.Entity;
using FrifloEntity = Friflo.Engine.ECS.Entity;

namespace FrifloGameScenarios;

public static class Program
{
    const int WarmupSeconds = 10;
    const int MeasureSeconds = 10;

    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--leader-projection")
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            LeaderProjection.Run(args.Contains("--smoke"));
            return;
        }

        if (args.Length > 0 && args[0] == "--profile")
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (args.Length > 1 && args[1] == "s5") { S5Profile.Run(); return; }
            S8Profile.Run();
            return;
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== MiniArch vs Friflo vs Arch: High-Pressure Game Scenario Benchmarks ===");
        Console.WriteLine($"Warmup: {WarmupSeconds}s, Measure: {MeasureSeconds}s per engine per scenario");
        Console.WriteLine();

        var all = new (string name, Func<IGameScenario> mini, Func<IGameScenario> friflo, Func<IGameScenario> arch)[]
        {
            ("S1-BulletHell",         ()=>new MiniBulletHell(),        ()=>new FrifloBulletHell(),        ()=>new ArchBulletHell()),
            ("S2-MMOZone",            ()=>new MiniMMOZone(),           ()=>new FrifloMMOZone(),           ()=>new ArchMMOZone()),
            ("S3-WaveSpawner",        ()=>new MiniWaveSpawner(),       ()=>new FrifloWaveSpawner(),       ()=>new ArchWaveSpawner()),
            ("S4-BuffSystem",         ()=>new MiniBuffSystem(),        ()=>new FrifloBuffSystem(),        ()=>new ArchBuffSystem()),
            ("S5-FullGameLoop",       ()=>new MiniFullGameLoop(),      ()=>new FrifloFullGameLoop(),      ()=>new ArchFullGameLoop()),
            ("S6-RPGStats",           ()=>new MiniRPGStats(),          ()=>new FrifloRPGStats(),          ()=>new ArchRPGStats()),
            ("S7-ConditionalEffects", ()=>new MiniConditionalEffects(),()=>new FrifloConditionalEffects(),()=>new ArchConditionalEffects()),
            ("S8-AIStateMachine",     ()=>new MiniAIStateMachine(),    ()=>new FrifloAIStateMachine(),    ()=>new ArchAIStateMachine()),
            ("S9-TeamAlternation",    ()=>new MiniTeamAlternation(),   ()=>new FrifloTeamAlternation(),   ()=>new ArchTeamAlternation()),
            ("S10-MixedLoad",         ()=>new MiniMixedLoad(),         ()=>new FrifloMixedLoad(),         ()=>new ArchMixedLoad()),
            ("S11-RandomEntityAccess",  ()=>new MiniRandomEntityAccess(), ()=>new FrifloRandomEntityAccess(), ()=>new ArchRandomEntityAccess()),
            ("S12-FollowTheLeader",     ()=>new MiniFollowTheLeader(),    ()=>new FrifloFollowTheLeader(),    ()=>new ArchFollowTheLeader()),
            ("S13-FragmentedQueries", ()=>new MiniFragmentedQueries(),  ()=>new FrifloFragmentedQueries(),  ()=>new ArchFragmentedQueries()),
            ("S14-ParallelBulletHell",()=>new MiniParallelBulletHell(),()=>new FrifloParallelBulletHell(), ()=>new ArchParallelBulletHell()),
            ("S15-SeqBeatPar",        ()=>new MiniSeqBeatPar(),        ()=>new FrifloParallelBulletHell(), ()=>new ArchParallelBulletHell()),
            ("S16-ParallelSkew",      ()=>new MiniParallelSkew(),      ()=>new FrifloParallelBulletHell(), ()=>new ArchParallelBulletHell()),
        };

        var scenarios = args.Length > 0
            ? all.Where(s => s.name.StartsWith(args[0], StringComparison.OrdinalIgnoreCase)).ToArray()
            : all;

        if (scenarios.Length == 0)
        {
            Console.WriteLine($"No scenario matches \"{args[0]}\". Available: {string.Join(", ", all.Select(s => s.name))}");
            return;
        }

        if (args.Length > 0)
        {
            Console.WriteLine($"Filter: \"{args[0]}\" -> {scenarios.Length} scenario(s) selected");
            Console.WriteLine();
        }

        Console.WriteLine($"{"Scenario",-22} | {"Engine",-10} | {"Ops/s",12} | {"Checksum",12} | {"GC Gen0/1/2",12} | {"Allocated B",14}");
        Console.WriteLine(new string('-', 102));

        foreach (var (name, mini, friflo, arch) in scenarios)
        {
            using (var s = mini()) { var r = RunTimed(s); Console.WriteLine($"{name,-22} | {"MiniArch",-10} | {r.OpsPerSec,12:F1} | {r.Checksum,12} | {r.GcCollections,12} | {r.AllocatedBytes,14}"); }
            GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers();
            using (var s = friflo()) { var r = RunTimed(s); Console.WriteLine($"{name,-22} | {"Friflo",-10} | {r.OpsPerSec,12:F1} | {r.Checksum,12} | {r.GcCollections,12} | {r.AllocatedBytes,14}"); }
            GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers();
            using (var s = arch()) { var r = RunTimed(s); Console.WriteLine($"{name,-22} | {"Arch",-10} | {r.OpsPerSec,12:F1} | {r.Checksum,12} | {r.GcCollections,12} | {r.AllocatedBytes,14}"); }
            GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers();
            Console.WriteLine();
        }
        Console.WriteLine("=== Benchmark Complete ===");
    }

    static ScenarioResult RunTimed(IGameScenario scenario)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < WarmupSeconds) scenario.RunIteration();
        GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        sw.Restart(); long iters = 0; long ck = 0;
        while (sw.Elapsed.TotalSeconds < MeasureSeconds) { ck += scenario.RunIteration(); iters++; }
        sw.Stop();
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        int d0 = GC.CollectionCount(0) - g0, d1 = GC.CollectionCount(1) - g1, d2 = GC.CollectionCount(2) - g2;
        return new ScenarioResult(iters / sw.Elapsed.TotalSeconds, ck, $"{d0}/{d1}/{d2}", allocatedBytes);
    }
}

public interface IGameScenario : IDisposable { void Warmup(int n); long RunIteration(); }
public readonly record struct ScenarioResult(double OpsPerSec, long Checksum, string GcCollections, long AllocatedBytes);

// ============================================================================
// S1: BulletHell — 100K entities, pure iteration throughput
// ============================================================================
public sealed class MiniBulletHell : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _q;
    public MiniBulletHell(){_w=new World();for(int i=0;i<100000;i++)_w.Create(new Position(i,i),new Velocity(1,1));_q=_w.Query(new QueryDescription().With<Position>().With<Velocity>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var c in _q.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sv[i].VY;}return s;}
}
public sealed class FrifloBulletHell : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<Position,Velocity> _q;
    public FrifloBulletHell(){_s=new EntityStore();for(int i=0;i<100000;i++)_s.CreateEntity(new Position(i,i),new Velocity(1,1));_q=_s.Query<Position,Velocity>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var(p,v,e)in _q.Chunks){var sp=p.Span;var sv=v.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VY;}return s;}
}

// ============================================================================
// S2: MMOZone — 30K entities across 8 archetypes
// ============================================================================
public sealed class MiniMMOZone : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _q;
    public MiniMMOZone(){_w=new World();int per=30000/8,idx=0;for(int a=0;a<8&&idx<30000;a++)for(int i=0;i<per&&idx<30000;i++,idx++){var e=_w.Create(new Position(idx,idx),new Health(100+idx%50),new Team(idx%4));switch(a){case 0:_w.Add(e,new Armor(10));break;case 1:_w.Add(e,new Mana(50));break;case 2:_w.Add(e,new Damage(5));_w.Add(e,new Shield(20));break;case 3:_w.Add(e,new Cooldown(0));_w.Add(e,new Stamina(30));break;case 4:_w.Add(e,new Velocity(0,0));break;case 5:_w.Add(e,new Velocity(0,0));_w.Add(e,new Armor(15));break;case 6:_w.Add(e,new Mana(30));_w.Add(e,new Damage(8));break;case 7:_w.Add(e,new Shield(10));_w.Add(e,new Stamina(20));_w.Add(e,new XP(0));break;}}_q=_w.Query(new QueryDescription().With<Position>().With<Health>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var c in _q.GetChunks()){var sp=c.GetSpan<Position>();var sh=c.GetSpan<Health>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sh[i].Value;}return s;}
}
public sealed class FrifloMMOZone : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<Position,Health> _q;
    public FrifloMMOZone(){_s=new EntityStore();int per=30000/8,idx=0;for(int a=0;a<8&&idx<30000;a++)for(int i=0;i<per&&idx<30000;i++,idx++){var e=_s.CreateEntity(new Position(idx,idx),new Health(100+idx%50),new Team(idx%4));switch(a){case 0:e.AddComponent(new Armor(10));break;case 1:e.AddComponent(new Mana(50));break;case 2:e.AddComponent(new Damage(5));e.AddComponent(new Shield(20));break;case 3:e.AddComponent(new Cooldown(0));e.AddComponent(new Stamina(30));break;case 4:e.AddComponent(new Velocity(0,0));break;case 5:e.AddComponent(new Velocity(0,0));e.AddComponent(new Armor(15));break;case 6:e.AddComponent(new Mana(30));e.AddComponent(new Damage(8));break;case 7:e.AddComponent(new Shield(10));e.AddComponent(new Stamina(20));e.AddComponent(new XP(0));break;}}_q=_s.Query<Position,Health>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var(p,h,e)in _q.Chunks){var sp=p.Span;var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sh[n].Value;}return s;}
}

// ============================================================================
// S3: WaveSpawner — spawn/despawn churn
// ============================================================================
public sealed class MiniWaveSpawner : IGameScenario
{
    readonly World _w; readonly Queue<MiniEntity> _a=new(); readonly MiniArch.Query _q; readonly Random _r=new(42);
    public MiniWaveSpawner(){_w=new World();for(int i=0;i<30000;i++){var e=_w.Create(new Position(i,i),new Velocity(i%5,i%5),new Lifetime(_r.Next(60,180)));_a.Enqueue(e);}_q=_w.Query(new QueryDescription().With<Lifetime>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;int sc=_r.Next(500,1500);for(int i=0;i<sc;i++){var e=_w.Create(new Position(_r.Next(1000),_r.Next(1000)),new Velocity(_r.Next(5),_r.Next(5)),new Lifetime(_r.Next(30,120)));_a.Enqueue(e);s+=e.Id;}foreach(var c in _q.GetChunks()){var sl=c.GetSpan<Lifetime>();for(int i=0;i<sl.Length;i++)s+=sl[i].Ticks;}int d=Math.Min(_a.Count-20000,2000);for(int i=0;i<d&&_a.Count>0;i++){var e=_a.Dequeue();_w.Destroy(e);s+=e.Id;}return s;}
}
public sealed class FrifloWaveSpawner : IGameScenario
{
    readonly EntityStore _s; readonly Queue<FrifloEntity> _a=new(); readonly ArchetypeQuery<Lifetime> _q; readonly Random _r=new(42);
    public FrifloWaveSpawner(){_s=new EntityStore();for(int i=0;i<30000;i++){var e=_s.CreateEntity(new Position(i,i),new Velocity(i%5,i%5),new Lifetime(_r.Next(60,180)));_a.Enqueue(e);}_q=_s.Query<Lifetime>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;int sc=_r.Next(500,1500);for(int i=0;i<sc;i++){var e=_s.CreateEntity(new Position(_r.Next(1000),_r.Next(1000)),new Velocity(_r.Next(5),_r.Next(5)),new Lifetime(_r.Next(30,120)));_a.Enqueue(e);s+=e.Id;}foreach(var(lt,e)in _q.Chunks){var sl=lt.Span;for(int n=0;n<e.Length;n++)s+=sl[n].Ticks;}int d=Math.Min(_a.Count-20000,2000);for(int i=0;i<d&&_a.Count>0;i++){var e=_a.Dequeue();e.DeleteEntity();s+=e.Id;}return s;}
}

// ============================================================================
// S4: BuffSystem — component add/remove stress
// ============================================================================
public sealed class MiniBuffSystem : IGameScenario
{
    readonly World _w; readonly MiniEntity[] _es; readonly MiniArch.Query _bq,_fq; readonly Random _r=new(42);
    public MiniBuffSystem(){_w=new World();_es=new MiniEntity[30000];for(int i=0;i<_es.Length;i++){_es[i]=_w.Create(new Position(i,i),new Health(100));if(_r.Next(2)==0)_w.Add(_es[i],new Burning(0));if(_r.Next(3)==0)_w.Add(_es[i],new Frozen(0));}_bq=_w.Query(new QueryDescription().With<Burning>().With<Health>());_fq=_w.Query(new QueryDescription().With<Frozen>().With<Position>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;for(int i=0;i<1500;i++){var e=_es[_r.Next(_es.Length)];if(_r.Next(2)==0){if(_w.Has<Burning>(e))_w.Remove<Burning>(e);else _w.Add(e,new Burning(0));}else{if(_w.Has<Frozen>(e))_w.Remove<Frozen>(e);else _w.Add(e,new Frozen(0));}s+=e.Id;}foreach(var c in _bq.GetChunks()){var sh=c.GetSpan<Health>();for(int i=0;i<sh.Length;i++)s+=sh[i].Value;}foreach(var c in _fq.GetChunks()){var sp=c.GetSpan<Position>();for(int i=0;i<sp.Length;i++)s+=sp[i].X;}return s;}
}
public sealed class FrifloBuffSystem : IGameScenario
{
    readonly EntityStore _s; readonly FrifloEntity[] _es; readonly ArchetypeQuery<Burning,Health> _bq; readonly ArchetypeQuery<Frozen,Position> _fq; readonly Random _r=new(42);
    public FrifloBuffSystem(){_s=new EntityStore();_es=new FrifloEntity[30000];for(int i=0;i<_es.Length;i++){_es[i]=_s.CreateEntity(new Position(i,i),new Health(100));if(_r.Next(2)==0)_es[i].AddComponent(new Burning(0));if(_r.Next(3)==0)_es[i].AddComponent(new Frozen(0));}_bq=_s.Query<Burning,Health>();_fq=_s.Query<Frozen,Position>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;for(int i=0;i<1500;i++){var e=_es[_r.Next(_es.Length)];if(_r.Next(2)==0){if(e.HasComponent<Burning>())e.RemoveComponent<Burning>();else e.AddComponent(new Burning(0));}else{if(e.HasComponent<Frozen>())e.RemoveComponent<Frozen>();else e.AddComponent(new Frozen(0));}s+=e.Id;}foreach(var(_,h,e)in _bq.Chunks){var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sh[n].Value;}foreach(var(_,p,e)in _fq.Chunks){var sp=p.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X;}return s;}
}

// ============================================================================
// S5: FullGameLoop — 4-system pipeline
// ============================================================================
public sealed class MiniFullGameLoop : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _mq,_cq,_hq; readonly Random _r=new(42);
    public MiniFullGameLoop(){_w=new World();for(int i=0;i<20000;i++)_w.Create(new Position(i%500,i/500),new Velocity(_r.Next(3)-1,_r.Next(3)-1),new Health(50+_r.Next(50)),new Team(i%4),new Damage(5+_r.Next(10)));_mq=_w.Query(new QueryDescription().With<Position>().With<Velocity>());_cq=_w.Query(new QueryDescription().With<Position>().With<Health>().With<Damage>().With<Team>());_hq=_w.Query(new QueryDescription().With<Health>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        foreach(var c in _mq.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sv[i].VX;}
        foreach(var c in _cq.GetChunks()){var sp=c.GetSpan<Position>();var sh=c.GetSpan<Health>();var sd=c.GetSpan<Damage>();var st=c.GetSpan<Team>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sh[i].Value+sd[i].Value+st[i].Value;}
        foreach(var c in _hq.GetChunks()){var sh=c.GetSpan<Health>();for(int i=0;i<sh.Length;i++)s+=sh[i].Value;}return s;}
}
public sealed class FrifloFullGameLoop : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<Position,Velocity> _mq; readonly ArchetypeQuery<Position,Health,Damage,Team> _cq; readonly ArchetypeQuery<Health> _hq; readonly Random _r=new(42);
    public FrifloFullGameLoop(){_s=new EntityStore();for(int i=0;i<20000;i++)_s.CreateEntity(new Position(i%500,i/500),new Velocity(_r.Next(3)-1,_r.Next(3)-1),new Health(50+_r.Next(50)),new Team(i%4),new Damage(5+_r.Next(10)));_mq=_s.Query<Position,Velocity>();_cq=_s.Query<Position,Health,Damage,Team>();_hq=_s.Query<Health>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var(p,v,e)in _mq.Chunks){var sp=p.Span;var sv=v.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VX;}foreach(var(p,h,d,t,e)in _cq.Chunks){var sp=p.Span;var sh=h.Span;var sd=d.Span;var st=t.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sh[n].Value+sd[n].Value+st[n].Value;}foreach(var(h,e)in _hq.Chunks){var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sh[n].Value;}return s;}
}

// ============================================================================
// S6: RPGStats — wide component access (5 comps)
// ============================================================================
public sealed class MiniRPGStats : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _q;
    public MiniRPGStats(){_w=new World();for(int i=0;i<40000;i++)_w.Create(new Position(i,i+1),new Velocity(i%5,i%5),new Health(100+i%50),new Mana(50+i%30),new Armor(10+i%20));_q=_w.Query(new QueryDescription().With<Position>().With<Velocity>().With<Health>().With<Mana>().With<Armor>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var c in _q.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();var sh=c.GetSpan<Health>();var sm=c.GetSpan<Mana>();var sa=c.GetSpan<Armor>();int n=sp.Length;for(int i=0;i<n;i++)s+=sp[i].X+sv[i].VY+sh[i].Value+sm[i].Value+sa[i].Value;}return s;}
}
public sealed class FrifloRPGStats : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<Position,Velocity,Health,Mana,Armor> _q;
    public FrifloRPGStats(){_s=new EntityStore();for(int i=0;i<40000;i++)_s.CreateEntity(new Position(i,i+1),new Velocity(i%5,i%5),new Health(100+i%50),new Mana(50+i%30),new Armor(10+i%20));_q=_s.Query<Position,Velocity,Health,Mana,Armor>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var(p,v,h,m,a,e)in _q.Chunks){var sp=p.Span;var sv=v.Span;var sh=h.Span;var sm=m.Span;var sa=a.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VY+sh[n].Value+sm[n].Value+sa[n].Value;}return s;}
}

// ============================================================================
// S7: ConditionalEffects — filtered With/Without
// ============================================================================
public sealed class MiniConditionalEffects : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _pq,_bq;
    public MiniConditionalEffects(){_w=new World();var r=new Random(42);for(int i=0;i<50000;i++){var e=_w.Create(new Position(i,i),new Health(100));if(r.Next(100)<40)_w.Add(e,new Poisoned(0));if(r.Next(100)<30)_w.Add(e,new Burning(0));if(r.Next(100)<5)_w.Add(e,new ImmuneToPoison(0));if(r.Next(100)<5)_w.Add(e,new FireResist(0));}_pq=_w.Query(new QueryDescription().With<Poisoned>().With<Health>().Without<ImmuneToPoison>());_bq=_w.Query(new QueryDescription().With<Burning>().With<Health>().Without<FireResist>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var c in _pq.GetChunks()){var sh=c.GetSpan<Health>();for(int i=0;i<sh.Length;i++)s+=sh[i].Value;}foreach(var c in _bq.GetChunks()){var sh=c.GetSpan<Health>();for(int i=0;i<sh.Length;i++)s+=sh[i].Value;}return s;}
}
public sealed class FrifloConditionalEffects : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<Poisoned,Health> _pq; readonly ArchetypeQuery<Burning,Health> _bq;
    public FrifloConditionalEffects(){_s=new EntityStore();var r=new Random(42);for(int i=0;i<50000;i++){var e=_s.CreateEntity(new Position(i,i),new Health(100));if(r.Next(100)<40)e.AddComponent(new Poisoned(0));if(r.Next(100)<30)e.AddComponent(new Burning(0));if(r.Next(100)<5)e.AddComponent(new ImmuneToPoison(0));if(r.Next(100)<5)e.AddComponent(new FireResist(0));}_pq=_s.Query<Poisoned,Health>().WithoutAllComponents(ComponentTypes.Get<ImmuneToPoison>());_bq=_s.Query<Burning,Health>().WithoutAllComponents(ComponentTypes.Get<FireResist>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var(_,h,e)in _pq.Chunks){var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sh[n].Value;}foreach(var(_,h,e)in _bq.Chunks){var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sh[n].Value;}return s;}
}

// ============================================================================
// S8: AIStateMachine — rapid archetype switching
// ============================================================================
public sealed class MiniAIStateMachine : IGameScenario
{
    readonly World _w; readonly MiniEntity[] _es; readonly MiniArch.Query _iq,_mq,_aq; readonly Random _r=new(42);
    public MiniAIStateMachine(){_w=new World();_es=new MiniEntity[30000];for(int i=0;i<_es.Length;i++)_es[i]=_w.Create(new Position(i,i),new StateIdle(0));_iq=_w.Query(new QueryDescription().With<StateIdle>().With<Position>());_mq=_w.Query(new QueryDescription().With<StateMove>().With<Position>());_aq=_w.Query(new QueryDescription().With<StateAttack>().With<Position>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;for(int i=0;i<_es.Length/5;i++){var e=_es[_r.Next(_es.Length)];if(_w.Has<StateIdle>(e))_w.Remove<StateIdle>(e);if(_w.Has<StateMove>(e))_w.Remove<StateMove>(e);if(_w.Has<StateAttack>(e))_w.Remove<StateAttack>(e);if(_w.Has<StateDead>(e))_w.Remove<StateDead>(e);switch(_r.Next(4)){case 0:_w.Add(e,new StateIdle(0));break;case 1:_w.Add(e,new StateMove(0));break;case 2:_w.Add(e,new StateAttack(0));break;case 3:_w.Add(e,new StateDead(0));break;}s+=e.Id;}foreach(var c in _iq.GetChunks()){var sp=c.GetSpan<Position>();for(int i=0;i<sp.Length;i++)s+=sp[i].X;}foreach(var c in _mq.GetChunks()){var sp=c.GetSpan<Position>();for(int i=0;i<sp.Length;i++)s+=sp[i].X;}foreach(var c in _aq.GetChunks()){var sp=c.GetSpan<Position>();for(int i=0;i<sp.Length;i++)s+=sp[i].X;}return s;}
}
public sealed class FrifloAIStateMachine : IGameScenario
{
    readonly EntityStore _s; readonly FrifloEntity[] _es; readonly ArchetypeQuery<StateIdle,Position> _iq; readonly ArchetypeQuery<StateMove,Position> _mq; readonly ArchetypeQuery<StateAttack,Position> _aq; readonly Random _r=new(42);
    public FrifloAIStateMachine(){_s=new EntityStore();_es=new FrifloEntity[30000];for(int i=0;i<_es.Length;i++)_es[i]=_s.CreateEntity(new Position(i,i),new StateIdle(0));_iq=_s.Query<StateIdle,Position>();_mq=_s.Query<StateMove,Position>();_aq=_s.Query<StateAttack,Position>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;for(int i=0;i<_es.Length/5;i++){var e=_es[_r.Next(_es.Length)];if(e.HasComponent<StateIdle>())e.RemoveComponent<StateIdle>();if(e.HasComponent<StateMove>())e.RemoveComponent<StateMove>();if(e.HasComponent<StateAttack>())e.RemoveComponent<StateAttack>();if(e.HasComponent<StateDead>())e.RemoveComponent<StateDead>();switch(_r.Next(4)){case 0:e.AddComponent(new StateIdle(0));break;case 1:e.AddComponent(new StateMove(0));break;case 2:e.AddComponent(new StateAttack(0));break;case 3:e.AddComponent(new StateDead(0));break;}s+=e.Id;}foreach(var(_,p,e)in _iq.Chunks){var sp=p.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X;}foreach(var(_,p,e)in _mq.Chunks){var sp=p.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X;}foreach(var(_,p,e)in _aq.Chunks){var sp=p.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X;}return s;}
}

// ============================================================================
// S9: TeamAlternation — alternating query access
// ============================================================================
public sealed class MiniTeamAlternation : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _aq,_bq; int _t;
    public MiniTeamAlternation(){_w=new World();for(int i=0;i<60000;i++){var e=_w.Create(new Position(i,i),new Health(100));if(i%2==0)_w.Add(e,new TagTeamA(0));else _w.Add(e,new TagTeamB(0));}_aq=_w.Query(new QueryDescription().With<TagTeamA>().With<Position>().With<Health>());_bq=_w.Query(new QueryDescription().With<TagTeamB>().With<Position>().With<Health>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){_t++;long s=0;var q=_t%2==1?_aq:_bq;foreach(var c in q.GetChunks()){var sp=c.GetSpan<Position>();var sh=c.GetSpan<Health>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sh[i].Value;}return s;}
}
public sealed class FrifloTeamAlternation : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<TagTeamA,Position,Health> _aq; readonly ArchetypeQuery<TagTeamB,Position,Health> _bq; int _t;
    public FrifloTeamAlternation(){_s=new EntityStore();for(int i=0;i<60000;i++){var e=_s.CreateEntity(new Position(i,i),new Health(100));if(i%2==0)e.AddComponent(new TagTeamA(0));else e.AddComponent(new TagTeamB(0));}_aq=_s.Query<TagTeamA,Position,Health>();_bq=_s.Query<TagTeamB,Position,Health>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){_t++;long s=0;if(_t%2==1){foreach(var(_,p,h,e)in _aq.Chunks){var sp=p.Span;var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sh[n].Value;}}else{foreach(var(_,p,h,e)in _bq.Chunks){var sp=p.Span;var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sh[n].Value;}}return s;}
}

// ============================================================================
// S10: MixedLoad — create + query + destroy combined
// ============================================================================
public sealed class MiniMixedLoad : IGameScenario
{
    readonly World _w; readonly Queue<MiniEntity> _q=new(); readonly MiniArch.Query _hq,_pq; readonly Random _r=new(42); int _n=15000;
    public MiniMixedLoad(){_w=new World();for(int i=0;i<15000;i++)_q.Enqueue(_w.Create(new Position(i,i),new Health(100),new Damage(5),new Team(i%4)));_hq=_w.Query(new QueryDescription().With<Health>().With<Team>());_pq=_w.Query(new QueryDescription().With<Position>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;for(int i=0;i<200;i++){var e=_w.Create(new Position(_n,_n),new Health(50+_r.Next(50)),new Damage(3+_r.Next(7)),new Team(_r.Next(4)));_q.Enqueue(e);_n++;s+=e.Id;}foreach(var c in _hq.GetChunks()){var sh=c.GetSpan<Health>();var st=c.GetSpan<Team>();for(int i=0;i<sh.Length;i++)s+=sh[i].Value+st[i].Value;}foreach(var c in _pq.GetChunks()){var sp=c.GetSpan<Position>();for(int i=0;i<sp.Length;i++)s+=sp[i].X;}int dc=Math.Min(200,_q.Count-10000);for(int i=0;i<dc&&_q.Count>0;i++){var e=_q.Dequeue();_w.Destroy(e);s+=e.Id;}return s;}
}
public sealed class FrifloMixedLoad : IGameScenario
{
    readonly EntityStore _s; readonly Queue<FrifloEntity> _q=new(); readonly ArchetypeQuery<Health,Team> _hq; readonly ArchetypeQuery<Position> _pq; readonly Random _r=new(42); int _n=15000;
    public FrifloMixedLoad(){_s=new EntityStore();for(int i=0;i<15000;i++)_q.Enqueue(_s.CreateEntity(new Position(i,i),new Health(100),new Damage(5),new Team(i%4)));_hq=_s.Query<Health,Team>();_pq=_s.Query<Position>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;for(int i=0;i<200;i++){var e=_s.CreateEntity(new Position(_n,_n),new Health(50+_r.Next(50)),new Damage(3+_r.Next(7)),new Team(_r.Next(4)));_q.Enqueue(e);_n++;s+=e.Id;}foreach(var(h,t,e)in _hq.Chunks){var sh=h.Span;var st=t.Span;for(int n=0;n<e.Length;n++)s+=sh[n].Value+st[n].Value;}foreach(var(p,e)in _pq.Chunks){var sp=p.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X;}int dc=Math.Min(200,_q.Count-10000);for(int i=0;i<dc&&_q.Count>0;i++){var e=_q.Dequeue();e.DeleteEntity();s+=e.Id;}return s;}
}

// ============================================================================
// S11: RandomEntityAccess — entity-level get/set
// ============================================================================
public sealed class MiniRandomEntityAccess : IGameScenario
{
    readonly World _w; readonly MiniEntity[] _es; readonly MiniArch.Query _q; readonly Random _r=new(42);
    public MiniRandomEntityAccess(){_w=new World();_es=new MiniEntity[30000];for(int i=0;i<30000;i++)_es[i]=_w.Create(new Position(i,i),new Health(100+i%50));_q=_w.Query(new QueryDescription().With<Position>().With<Health>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        for(int i=0;i<2000;i++){var e=_es[_r.Next(30000)];ref var h=ref _w.GetRef<Health>(e);s+=h.Value;h.Value--;ref var p=ref _w.GetRef<Position>(e);s+=p.X+p.Y;p.X++;p.Y++;}
        foreach(var c in _q.GetChunks()){var sp=c.GetSpan<Position>();var sh=c.GetSpan<Health>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sh[i].Value;}return s;}
}
public sealed class FrifloRandomEntityAccess : IGameScenario
{
    readonly EntityStore _s; readonly FrifloEntity[] _es; readonly ArchetypeQuery<Position,Health> _q; readonly Random _r=new(42);
    public FrifloRandomEntityAccess(){_s=new EntityStore();_es=new FrifloEntity[30000];for(int i=0;i<30000;i++)_es[i]=_s.CreateEntity(new Position(i,i),new Health(100+i%50));_q=_s.Query<Position,Health>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        for(int i=0;i<2000;i++){var e=_es[_r.Next(30000)];var h=e.GetComponent<Health>();s+=h.Value;h.Value-=1;e.AddComponent(h);var p=e.GetComponent<Position>();s+=p.X+p.Y;p.X+=1;p.Y+=1;e.AddComponent(p);}
        foreach(var(p,h,e)in _q.Chunks){var sp=p.Span;var sh=h.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sh[n].Value;}return s;}
}

// ============================================================================
// S12: FollowTheLeader — cross-entity lookup during chunk iteration
// ============================================================================
public sealed class MiniFollowTheLeader : IGameScenario
{
    readonly World _w; readonly MiniEntity[] _ld; readonly MiniArch.Query _fq,_lq;
    public MiniFollowTheLeader(){_w=new World();_ld=new MiniEntity[100];
        for(int i=0;i<100;i++)_ld[i]=_w.Create(new Position(i*10,i*10),new Velocity(1,1));
        for(int i=0;i<20000;i++)_w.Create(new Position(i,i+1),new LeaderIdx(i%100));
        _fq=_w.Query(new QueryDescription().With<Position>().With<LeaderIdx>());
        _lq=_w.Query(new QueryDescription().With<Position>().With<Velocity>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        foreach(var c in _fq.GetChunks()){var sp=c.GetSpan<Position>();var sl=c.GetSpan<LeaderIdx>();for(int i=0;i<sp.Length;i++){ref var lp=ref _w.GetRef<Position>(_ld[sl[i].Value]);s+=sp[i].X+lp.X+sp[i].Y+lp.Y;}}
        foreach(var c in _lq.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();for(int i=0;i<sp.Length;i++)s+=sp[i].X+sv[i].VX;}return s;}
}
public sealed class FrifloFollowTheLeader : IGameScenario
{
    readonly EntityStore _s; readonly FrifloEntity[] _ld; readonly ArchetypeQuery<Position,LeaderIdx> _fq; readonly ArchetypeQuery<Position,Velocity> _lq;
    public FrifloFollowTheLeader(){_s=new EntityStore();_ld=new FrifloEntity[100];
        for(int i=0;i<100;i++)_ld[i]=_s.CreateEntity(new Position(i*10,i*10),new Velocity(1,1));
        for(int i=0;i<20000;i++)_s.CreateEntity(new Position(i,i+1),new LeaderIdx(i%100));
        _fq=_s.Query<Position,LeaderIdx>();_lq=_s.Query<Position,Velocity>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        foreach(var(p,l,e)in _fq.Chunks){var sp=p.Span;var sl=l.Span;for(int n=0;n<e.Length;n++){var lp=_ld[sl[n].Value].GetComponent<Position>();s+=sp[n].X+lp.X+sp[n].Y+lp.Y;}}
        foreach(var(p,v,e)in _lq.Chunks){var sp=p.Span;var sv=v.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VX;}return s;}
}

// ============================================================================
// S13: FragmentedQueries — 30K entities across ~70 archetypes (random 4/8 tags)
// ============================================================================
public sealed class MiniFragmentedQueries : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _qAll,_qMid,_qNarrow;
    public MiniFragmentedQueries(){_w=new World();var r=new Random(42);
        for(int i=0;i<30000;i++){var pool=new int[]{0,1,2,3,4,5,6,7};var sz=8;var chosen=new int[4];
            for(int j=0;j<4;j++){var pick=r.Next(sz);chosen[j]=pool[pick];pool[pick]=pool[--sz];}
            var e=_w.Create(new Position(i,i),new Velocity(1,1));
            for(int j=0;j<4;j++){switch(chosen[j]){case 0:_w.Add(e,new FragTag0(0));break;case 1:_w.Add(e,new FragTag1(0));break;case 2:_w.Add(e,new FragTag2(0));break;case 3:_w.Add(e,new FragTag3(0));break;case 4:_w.Add(e,new FragTag4(0));break;case 5:_w.Add(e,new FragTag5(0));break;case 6:_w.Add(e,new FragTag6(0));break;case 7:_w.Add(e,new FragTag7(0));break;}}}
        _qAll=_w.Query(new QueryDescription().With<Position>().With<Velocity>());
        _qMid=_w.Query(new QueryDescription().With<FragTag0>().With<Position>().With<Velocity>());
        _qNarrow=_w.Query(new QueryDescription().With<FragTag0>().With<FragTag1>().With<Position>().With<Velocity>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        foreach(var c in _qAll.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();int n=sp.Length;for(int i=0;i<n;i++)s+=sp[i].X+sv[i].VY;}
        foreach(var c in _qMid.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();int n=sp.Length;for(int i=0;i<n;i++)s+=sp[i].X+sv[i].VY;}
        foreach(var c in _qNarrow.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();int n=sp.Length;for(int i=0;i<n;i++)s+=sp[i].X+sv[i].VY;}return s;}
}
public sealed class FrifloFragmentedQueries : IGameScenario
{
    readonly EntityStore _s; readonly ArchetypeQuery<Position,Velocity> _qAll; readonly ArchetypeQuery<FragTag0,Position,Velocity> _qMid; readonly ArchetypeQuery<FragTag0,FragTag1,Position,Velocity> _qNarrow;
    public FrifloFragmentedQueries(){_s=new EntityStore();var r=new Random(42);
        for(int i=0;i<30000;i++){var pool=new int[]{0,1,2,3,4,5,6,7};var sz=8;var chosen=new int[4];
            for(int j=0;j<4;j++){var pick=r.Next(sz);chosen[j]=pool[pick];pool[pick]=pool[--sz];}
            var e=_s.CreateEntity(new Position(i,i),new Velocity(1,1));
            for(int j=0;j<4;j++){switch(chosen[j]){case 0:e.AddComponent(new FragTag0(0));break;case 1:e.AddComponent(new FragTag1(0));break;case 2:e.AddComponent(new FragTag2(0));break;case 3:e.AddComponent(new FragTag3(0));break;case 4:e.AddComponent(new FragTag4(0));break;case 5:e.AddComponent(new FragTag5(0));break;case 6:e.AddComponent(new FragTag6(0));break;case 7:e.AddComponent(new FragTag7(0));break;}}}
        _qAll=_s.Query<Position,Velocity>();_qMid=_s.Query<FragTag0,Position,Velocity>();_qNarrow=_s.Query<FragTag0,FragTag1,Position,Velocity>();}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;
        foreach(var(p,v,e)in _qAll.Chunks){var sp=p.Span;var sv=v.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VY;}
        foreach(var(_,p,v,e)in _qMid.Chunks){var sp=p.Span;var sv=v.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VY;}
        foreach(var(_,__,p,v,e)in _qNarrow.Chunks){var sp=p.Span;var sv=v.Span;for(int n=0;n<e.Length;n++)s+=sp[n].X+sv[n].VY;}return s;}
}

// ============================================================================
// S15: SequentialBeatParallel — MiniArch sequential vs Friflo+Arch parallel on same hash workload
// ============================================================================
public sealed class MiniSeqBeatPar : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _q;
    public MiniSeqBeatPar(){_w=new World();for(int i=0;i<100000;i++)_w.Create(new Position(i,i),new Velocity(1,1));_q=_w.Query(new QueryDescription().With<Position>().With<Velocity>());}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){long s=0;foreach(var c in _q.GetChunks()){var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();int n=sp.Length;for(int i=0;i<n;i++)s+=sp[i].X*17+sp[i].Y*13+sv[i].VX*31+sv[i].VY*7;}return s;}
}

// ============================================================================
// S14: ParallelBulletHell — 100K entities, parallel chunk/entity query (read-only hash)
// ============================================================================
public sealed class MiniParallelBulletHell : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _q; ChunkAction _body; long _sum;
    public MiniParallelBulletHell(){_w=new World();for(int i=0;i<100000;i++)_w.Create(new Position(i,i),new Velocity(1,1));_q=_w.Query(new QueryDescription().With<Position>().With<Velocity>());_body=c=>{long local=0;var sp=c.GetSpan<Position>();var sv=c.GetSpan<Velocity>();int n=sp.Length;for(int i=0;i<n;i++)local+=sp[i].X*17+sp[i].Y*13+sv[i].VX*31+sv[i].VY*7;Interlocked.Add(ref _sum,local);};}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){_sum=0;_q.ForEachChunkParallel(_body);return _sum;}
}
// ============================================================================
// S16: ParallelSkew — S14's 100K rows plus 64 empty matching archetypes, so the
// matched views outnumber the cores while one view holds every row. MiniArch only:
// the Friflo/Arch rows rerun the unskewed S14 workload as a reference.
// ============================================================================
public sealed class MiniParallelSkew : IGameScenario
{
    readonly World _w; readonly MiniArch.Query _q; ChunkAction _body; long _sum;
    public MiniParallelSkew()
    {
        _w = new World();
        for (int i = 0; i < 100000; i++) _w.Create(new Position(i, i), new Velocity(1, 1));
        // Each tag subset is one more matching archetype; destroying its only entity
        // leaves the archetype matched but empty (archetypes are never removed).
        for (int mask = 1; mask <= 64; mask++)
        {
            var e = _w.Create(new Position(0, 0), new Velocity(1, 1));
            if ((mask & 1) != 0) _w.Add(e, new FragTag0(0));
            if ((mask & 2) != 0) _w.Add(e, new FragTag1(0));
            if ((mask & 4) != 0) _w.Add(e, new FragTag2(0));
            if ((mask & 8) != 0) _w.Add(e, new FragTag3(0));
            if ((mask & 16) != 0) _w.Add(e, new FragTag4(0));
            if ((mask & 32) != 0) _w.Add(e, new FragTag5(0));
            if ((mask & 64) != 0) _w.Add(e, new FragTag6(0));
            _w.Destroy(e);
        }
        _q = _w.Query(new QueryDescription().With<Position>().With<Velocity>());
        _body = c => { long local = 0; var sp = c.GetSpan<Position>(); var sv = c.GetSpan<Velocity>(); int n = sp.Length; for (int i = 0; i < n; i++) local += sp[i].X * 17 + sp[i].Y * 13 + sv[i].VX * 31 + sv[i].VY * 7; Interlocked.Add(ref _sum, local); };
    }
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){_sum=0;_q.ForEachChunkParallel(_body);return _sum;}
}
public sealed class FrifloParallelBulletHell : IGameScenario
{
    readonly EntityStore _s; QueryJob<Position,Velocity> _job; long _sum;
    public FrifloParallelBulletHell(){_s=new EntityStore{JobRunner=new ParallelJobRunner(Environment.ProcessorCount)};for(int i=0;i<100000;i++)_s.CreateEntity(new Position(i,i),new Velocity(1,1));var q=_s.Query<Position,Velocity>();        _job=q.ForEach((c1,c2,e)=>{var sp=c1.Span;var sv=c2.Span;long local=0;for(int n=0;n<e.Length;n++)local+=sp[n].X*17+sp[n].Y*13+sv[n].VX*31+sv[n].VY*7;Interlocked.Add(ref _sum,local);});_job.MinParallelChunkLength=1;}
    public void Warmup(int n){for(int i=0;i<n;i++)RunIteration();}public void Dispose(){}
    [MethodImpl(MethodImplOptions.NoInlining)]public long RunIteration(){_sum=0;_job.RunParallel();return _sum;}
}
