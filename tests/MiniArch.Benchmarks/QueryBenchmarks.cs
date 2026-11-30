using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Arch.Core;
using BenchmarkDotNet.Attributes;
using MiniArch.Core;

namespace MiniArchBenchmarks;

using ArchQueryDescription = Arch.Core.QueryDescription;
using MiniQueryCache = MiniArch.Core.QueryCache;
using MiniComponentType = MiniArch.Core.ComponentType;
using MiniQueryDescription = MiniArch.QueryDescription;

public class QueryBenchmarks
{
    [Params(128, 256, 512, 1024, 2048, 10_000, 50_000, 100_000)]
    public int EntityCount { get; set; }

    private MiniComplexQueryWorldState _miniState = null!;
    private ArchComplexQueryWorldState _archState = null!;

    [IterationSetup]
    public void IterationSetup()
    {
        _miniState = BenchmarkWorldFactory.CreateMiniComplexQueryWorld(EntityCount);
        _archState = BenchmarkWorldFactory.CreateArchComplexQueryWorld(EntityCount);
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        _archState.Dispose();
    }

    [Benchmark(Description = "Arch complex query WithAll execute")]
    public int Arch_WithAll_Execute()
    {
        var description = new ArchQueryDescription()
            .WithAll<Position, Velocity, Health, Team>();

        return ExecuteArchQuery(description);
    }

    [Benchmark(Description = "MiniArch complex query WithAll execute")]
    public int MiniArch_WithAll_Execute()
    {
        var description = new MiniQueryDescription()
            .With<Position>()
            .With<Velocity>()
            .With<Health>()
            .With<Team>();
        var query = _miniState.World.GetOrCreateQueryCache(in description);

        return ExecuteMiniQuery(query);
    }

    [Benchmark(Description = "Arch complex query WithAll execute warmed")]
    public int Arch_WithAll_Execute_Warmed()
    {
        return ExecuteArchQuery(_archState.WithAllDescription);
    }

    [Benchmark(Description = "MiniArch complex query WithAll execute warmed")]
    public int MiniArch_WithAll_Execute_Warmed()
    {
        return ExecuteMiniQuery(_miniState.WithAllQuery);
    }

    [Benchmark(Description = "MiniArch complex query WithAll components execute warmed row-wise")]
    public int MiniArch_WithAll_Components_Execute_Warmed_RowWise()
    {
        return ExecuteMiniComponentQueryRowWise(_miniState.WithAllQuery, _miniState.PositionType, _miniState.VelocityType);
    }

    [Benchmark(Description = "MiniArch complex query WithAll components execute warmed span")]
    public int MiniArch_WithAll_Components_Execute_Warmed_Span()
    {
        return ExecuteMiniComponentQuerySpan(_miniState.WithAllQuery, _miniState.PositionType, _miniState.VelocityType);
    }

    [Benchmark(Description = "Arch complex query WithAll components execute warmed span")]
    public int Arch_WithAll_Components_Execute_Warmed_Span()
    {
        return ExecuteArchComponentQuerySpan(_archState.WithAllDescription);
    }

    [Benchmark(Description = "Arch complex query WithAll+Without execute")]
    public int Arch_WithAll_Without_Execute()
    {
        var description = new ArchQueryDescription()
            .WithAll<Position, Velocity, Health, Team>()
            .WithNone<ExcludedTag>();

        return ExecuteArchQuery(description);
    }

    [Benchmark(Description = "MiniArch complex query WithAll+Without execute")]
    public int MiniArch_WithAll_Without_Execute()
    {
        var description = new MiniQueryDescription()
            .With<Position>()
            .With<Velocity>()
            .With<Health>()
            .With<Team>()
            .Without<ExcludedTag>();
        var query = _miniState.World.GetOrCreateQueryCache(in description);

        return ExecuteMiniQuery(query);
    }

    [Benchmark(Description = "Arch complex query WithAll+Without execute warmed")]
    public int Arch_WithAll_Without_Execute_Warmed()
    {
        return ExecuteArchQuery(_archState.WithAllWithoutDescription);
    }

    [Benchmark(Description = "MiniArch complex query WithAll+Without execute warmed")]
    public int MiniArch_WithAll_Without_Execute_Warmed()
    {
        return ExecuteMiniQuery(_miniState.WithAllWithoutQuery);
    }

    [Benchmark(Description = "Arch complex query WithAll+Any execute")]
    public int Arch_WithAll_Any_Execute()
    {
        var description = new ArchQueryDescription()
            .WithAll<Position, Velocity, Health, Team>()
            .WithAny<AnyTagA, AnyTagB>();

        return ExecuteArchQuery(description);
    }

    [Benchmark(Description = "MiniArch complex query WithAll+Any execute")]
    public int MiniArch_WithAll_Any_Execute()
    {
        var description = new MiniQueryDescription()
            .With<Position>()
            .With<Velocity>()
            .With<Health>()
            .With<Team>()
            .WithAny<AnyTagA>()
            .WithAny<AnyTagB>();
        var query = _miniState.World.GetOrCreateQueryCache(in description);

        return ExecuteMiniQuery(query);
    }

    [Benchmark(Description = "Arch complex query WithAll+Any execute warmed")]
    public int Arch_WithAll_Any_Execute_Warmed()
    {
        return ExecuteArchQuery(_archState.WithAllAnyDescription);
    }

    [Benchmark(Description = "MiniArch complex query WithAll+Any execute warmed")]
    public int MiniArch_WithAll_Any_Execute_Warmed()
    {
        return ExecuteMiniQuery(_miniState.WithAllAnyQuery);
    }

    private int ExecuteMiniQuery(MiniQueryCache query)
    {
        var checksum = 0;
        var archetypes = query.GetArchetypeSpan();
        for (var archetypeIndex = 0; archetypeIndex < archetypes.Length; archetypeIndex++)
        {
            var archetype = archetypes[archetypeIndex];
            for (var chunk = 0; chunk < archetype.ChunkCount; chunk++)
            {
                var entities = archetype.GetChunkEntities(chunk);
                for (var row = 0; row < entities.Length; row++)
                {
                    checksum += entities[row].Id;
                }
            }
        }

        return checksum;
    }

    [Benchmark(Description = "MiniArch complex query WithAll execute warmed SIMD")]
    public int MiniArch_WithAll_Execute_Warmed_SIMD()
    {
        return ExecuteMiniQuerySimd(_miniState.WithAllQuery);
    }

    private static int ExecuteMiniQuerySimd(MiniQueryCache query)
    {
        var checksum = 0;
        var archetypes = query.GetArchetypeSpan();
        var vecSize = Vector<int>.Count;
        Span<int> gatherBuf = stackalloc int[vecSize];
        for (var archetypeIndex = 0; archetypeIndex < archetypes.Length; archetypeIndex++)
        {
            var archetype = archetypes[archetypeIndex];
            for (var chunk = 0; chunk < archetype.ChunkCount; chunk++)
            {
                var entities = archetype.GetChunkEntities(chunk);
                var ids = MemoryMarshal.Cast<MiniArch.Entity, int>(entities);
                var count = entities.Length;

                var acc = Vector<int>.Zero;
                var i = 0;
                var batchLimit = count - (count % vecSize);
                for (; i < batchLimit; i += vecSize)
                {
                    for (var j = 0; j < vecSize; j++)
                    {
                        gatherBuf[j] = ids[(i + j) * 2];
                    }
                    acc += new Vector<int>(gatherBuf);
                }
                checksum += Vector.Dot(acc, Vector<int>.One);

                for (; i < count; i++)
                {
                    checksum += ids[i * 2];
                }
            }
        }

        return checksum;
    }

    [Benchmark(Description = "MiniArch complex query WithAll components execute warmed span SIMD")]
    public int MiniArch_WithAll_Components_Execute_Warmed_Span_SIMD()
    {
        return ExecuteMiniComponentQuerySpanSimd(_miniState.WithAllQuery, _miniState.PositionType, _miniState.VelocityType);
    }

    private static int ExecuteMiniComponentQuerySpanSimd(MiniQueryCache query, MiniComponentType positionType, MiniComponentType velocityType)
    {
        var checksum = 0;
        var archetypes = query.GetArchetypeSpan();
        var vecSize = Vector<int>.Count;
        Span<int> gatherBuf = stackalloc int[vecSize];
        for (var archetypeIndex = 0; archetypeIndex < archetypes.Length; archetypeIndex++)
        {
            var archetype = archetypes[archetypeIndex];
            var positions = archetype.GetFlatComponentSpan<Position>(positionType);
            var velocities = archetype.GetFlatComponentSpan<Velocity>(velocityType);
            var posData = MemoryMarshal.Cast<Position, int>(positions);
            var velData = MemoryMarshal.Cast<Velocity, int>(velocities);
            var count = positions.Length;

            var accX = Vector<int>.Zero;
            var accY = Vector<int>.Zero;
            var i = 0;
            var batchLimit = count - (count % vecSize);
            for (; i < batchLimit; i += vecSize)
            {
                for (var j = 0; j < vecSize; j++)
                {
                    gatherBuf[j] = posData[(i + j) * 2];
                }
                accX += new Vector<int>(gatherBuf);
                for (var j = 0; j < vecSize; j++)
                {
                    gatherBuf[j] = velData[(i + j) * 2 + 1];
                }
                accY += new Vector<int>(gatherBuf);
            }
            checksum += Vector.Dot(accX, Vector<int>.One) + Vector.Dot(accY, Vector<int>.One);

            for (; i < count; i++)
            {
                checksum += posData[i * 2] + velData[i * 2 + 1];
            }
        }

        return checksum;
    }

    private static int ExecuteMiniComponentQueryRowWise(MiniQueryCache query, MiniComponentType positionType, MiniComponentType velocityType)
    {
        var checksum = 0;
        var archetypes = query.GetArchetypeSpan();

        for (var archetypeIndex = 0; archetypeIndex < archetypes.Length; archetypeIndex++)
        {
            var archetype = archetypes[archetypeIndex];
            if (!archetype.TryGetComponentIndex(positionType, out var positionColumnIndex))
                continue;
            if (!archetype.TryGetComponentIndex(velocityType, out var velocityColumnIndex))
                continue;

            for (var row = 0; row < archetype.EntityCount; row++)
            {
                var position = archetype.GetComponentAt<Position>(positionColumnIndex, row);
                var velocity = archetype.GetComponentAt<Velocity>(velocityColumnIndex, row);
                checksum += position.X + velocity.Y;
            }
        }

        return checksum;
    }

    private static int ExecuteMiniComponentQuerySpan(MiniQueryCache query, MiniComponentType positionType, MiniComponentType velocityType)
    {
        var checksum = 0;
        var archetypes = query.GetArchetypeSpan();
        for (var archetypeIndex = 0; archetypeIndex < archetypes.Length; archetypeIndex++)
        {
            var archetype = archetypes[archetypeIndex];
            var positions = archetype.GetFlatComponentSpan<Position>(positionType);
            var velocities = archetype.GetFlatComponentSpan<Velocity>(velocityType);
            for (var row = 0; row < positions.Length; row++)
            {
                checksum += positions[row].X + velocities[row].Y;
            }
        }

        return checksum;
    }

    private int ExecuteArchQuery(ArchQueryDescription description)
    {
        var checksum = 0;
        var query = _archState.World.Query(in description);
        foreach (var chunk in query)
        {
            for (var row = 0; row < chunk.Count; row++)
            {
                checksum += chunk.Entity(row).Id;
            }
        }

        return checksum;
    }

    private int ExecuteArchComponentQuerySpan(ArchQueryDescription description)
    {
        var checksum = 0;
        var query = _archState.World.Query(in description);
        foreach (var chunk in query)
        {
            var positions = chunk.GetSpan<Position>();
            var velocities = chunk.GetSpan<Velocity>();
            for (var row = 0; row < positions.Length; row++)
            {
                checksum += positions[row].X + velocities[row].Y;
            }
        }

        return checksum;
    }
}
