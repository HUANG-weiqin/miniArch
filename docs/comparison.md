# MiniArch vs 其他 ECS 库

与其他 C# ECS 库（[Arch](https://github.com/genaray/Arch)、[Friflo](https://github.com/friflo/Friflo.Engine.ECS)、[DefaultEcs](https://github.com/Doraku/DefaultEcs)）的对比。

## 功能矩阵

| 功能 | MiniArch | Arch | Friflo | DefaultEcs |
|---|---|---|---|---|
| Archetype ECS | ✅ | ✅ | ✅ | ✅ (混合) |
| Chunk 级迭代 | ✅ | ✅ | ✅ | ❌ |
| Query With/Without | ✅ | ✅ | ✅ | ✅ |
| Query WithAny | ✅ | ❌ | ✅ | ❌ |
| CommandBuffer / CommandStream | ✅ | ✅ | ✅ | ❌ |
| Ref 返回组件访问 | ✅ | ✅ | ❌（值拷贝） | ❌ |
| 内置 Entity 父子层级 | ❌（扁平实体；[迁移说明](../.knowledge/kb-hierarchy-runtime.md)） | ❌ | ✅ | ❌ |
| **帧同步（Lockstep）专属** | | | | |
| **FrameDelta（帧增量）** | ✅ **独有** | ❌ | ❌ | ❌ |
| **Snapshot() 提取可序列化增量** | ✅ **独有** | ❌ | ❌ | ❌ |
| **CommandStream.Replay(FrameDelta)** | ✅ **独有** | ❌ | ❌ | ❌ |
| **Replay 时 ID 一致性校验** | ✅ **独有** | ❌ | ❌ | ❌ |
| **World.Clone() 分支/独立副本** | ✅ **独有** | ❌ | ❌ | ❌ |
| **CaptureState/RestoreState（原地零分配回滚，多帧窗口）** | ✅ **独有** | ❌ | ❌ | ❌ |
| **WorldSnapshot（二进制序列化）** | ✅ | ❌ | ❌ | ❌ |
| **SubmitAndSnapshotAsync（流水线）** | ✅ **独有** | ❌ | ❌ | ❌ |
| **多帧跨 World 模糊重放测试** | ✅ **独有** | ❌ | ❌ | ❌ |
| **性能** | | | | |
| **CommandStream**（字节流录制） | ✅ **独有** | ❌ | ❌ | ❌ |

## 基准测试（公平对比）

每节注明产生数据的 harness（均在 `tools/perf/` 下），所有引擎执行相同的工作量，使用 Release 编译。15 场景跨库对比的版本化记录（日期、库版本、环境、原始结果）只保存在 [`.knowledge/kb-ecs-comparison.md`](../.knowledge/kb-ecs-comparison.md)，这里不复制其数字。

> **测试环境：** 11th Gen Intel Core i5-1135G7 @ 2.40GHz, 4 cores / 8 threads, Windows 11, .NET 8.0

### 1. CommandStream 游戏稳态场景（MiniArch vs Friflo）

三种拟真游戏负载（`tools/perf/CommandBufferGame.Perf`）：

| 场景 | **MiniArch CommandStream** | Friflo | Stream vs Friflo |
|---|---|---|---|
| SteadyCombat（20K 角色 + 8K 弹幕） | **3,486** t/s | 3,254 | **+7%** |
| ParticleStorm（4K/帧 粒子创建销毁） | **1,502** t/s | 1,517 | -1%（持平） |
| HeroLight（1K 角色，轻量请求） | **343,918** t/s | 342,476 | **+0.4%** |

MiniArch CommandStream 在这三个场景中与 Friflo 持平或略快。

### 2. 15 游戏场景全面对比（MiniArch vs Friflo vs Arch）

即时 API 调用（非延迟路径）的 15 个场景由 `tools/perf/FrifloGameScenarios.Perf` 测量，最新完整一轮（含库版本、硬件与读数边界）见 [`kb-ecs-comparison.md`](../.knowledge/kb-ecs-comparison.md)。各库各有强项，MiniArch 不是全面领先；最明显的弱项是 S12（跨实体跟随）与 S8（Archetype 切换）。

### 3. 内存稳定性（Hero 管道回归门禁）

`tools/perf/HeroComing.Perf` 是单库架构回归门禁，不是跨库对比；当前 baseline、吞吐阈值与内存/GC 判据见 [`kb-hero-pipeline-regression.md`](../.knowledge/kb-hero-pipeline-regression.md)。

### 4. BDN 统计基准：MixedLoad Archetype Scaling 矩阵

使用 BenchmarkDotNet `[Params]` 机制，单次运行覆盖 1/4/8/16 archetype × 5 引擎变体（20 个 benchmark），自动输出 Mean / Error (99.9% CI) / StdDev / Allocated。

> **测试环境：** AMD Ryzen 7 5700X3D (8C/16T), Windows 11, .NET 8.0.28, BenchmarkDotNet v0.14.0
>
> **场景设计：** 15K 实体，每帧 create 200 + structural change 20（Burning Add/Remove toggle）+ 2 个 chunk 级查询 + destroy 200。所有引擎使用各自的标准 chunk 遍历 API（公平对比，非不对称最快路径）。SIMD 变体使用 `Vector256<int>` + `MemoryMarshal.Cast` 手写向量化。源码：`tools/perf/S10Simd.Perf/`。

| 引擎 | 1 arch | 4 arch | 8 arch | 16 arch | 退化 (1→16) |
|---|---:|---:|---:|---:|---:|
| **MiniArch SIMD** | **35.94** | **39.99** | **42.20** | **44.67** | +24% |
| MiniArch Scalar | 52.38 | 52.73 | 54.49 | 64.63 | +23% |
| Friflo SIMD | 41.31 | 42.95 | 48.50 | 54.17 | +31% |
| Friflo Scalar | 51.52 | 54.80 | 61.90 | 67.45 | +31% |
| Arch Scalar | 70.08 | 72.91 | 74.07 | 79.00 | +13% |

（μs/帧，Error ±0.06~1.58 μs，全零 GC 分配）

**关键发现：**

1. **MiniArch SIMD 全程最快**——16 archetype 时 44.67 μs vs Friflo SIMD 54.17 μs（**快 18%**，99.9% CI 不重叠）。

2. **1 archetype scalar 持平**（MiniArch 52.38 ≈ Friflo 51.52，CI 重叠）→ 单 archetype 测试会掩盖 MiniArch 的真实优势。真实游戏 16+ archetype 是常态，多 archetype 数据才是有意义的对比。

3. **MiniArch archetype scaling 更优**（退化 +23% vs Friflo +31%）。1→4 几乎零退化（+1%），8→16 才明显（+19%）。

4. **BDN 统计严谨性**：99.9% CI + 自动离群值剔除 + 字节级分配追踪，结论可证伪。

---

## MiniArch 的独特优势

### 1. 帧同步（Lockstep）原生支持

帧同步的核心需求：服务端录制一帧的变更 → 序列化发送客户端 → 客户端回放产生完全一致的状态。

#### Arch 的方式

Arch 的 `CommandBuffer.Create()` 源码：
```csharp
// Arch: Create 时返回负 ID 占位符，Playback 时才分配真 ID
public Entity Create(ComponentType[] types) {
    var entity = new Entity(-(Size + 1), -1); // ← 临时占位符
    return entity;
}
```

Arch 的实体 ID **在回放时才确定**，序列化 buffer 发给客户端后无法确保两端 ID 一致。

#### Friflo 的方式

Friflo 的 `CommandBuffer.CreateEntity()` 预分配 ID，但缺少 `Snapshot()`、`Replay()` 等帧同步所需的 API。你需要自己实现 delta 提取、跨 World 回放、ID 校验。

#### MiniArch 的方式

```csharp
var authority = new CommandStream(world);
var delta = authority.Snapshot();   // 生成自包含 FrameDelta
authority.Submit();                  // 应用本地
// 网络发送 delta 到其他客户端
var replica = new CommandStream(replicaWorld);
replica.Replay(delta);              // 自动校验 ID 一致性
```

| 差距 | MiniArch | Friflo |
|---|---|---|
| **`Snapshot()` 提取 delta** | ✅ | ❌ |
| **`Replay(FrameDelta)`** | ✅ | ❌ |
| **Replay 时的 ID 一致性校验** | ✅ | ❌ |
| **`CaptureState/RestoreState`（原地回滚，多帧窗口）** | ✅ | ❌ |
| **`World.Clone()`（独立副本/分支）** | ✅ | ❌ |

### 2. SubmitAndSnapshotAsync — 流水线并行

录制 + 提交 + 快照构建**流水线并行**，主线程不阻塞：

```csharp
var stream = new CommandStream(world);
Task<FrameDelta> deltaTask = stream.SubmitAndSnapshotAsync();
// 主线程可以立即开始下一帧的查询或录制
```

### 3. 简洁、完整的 API

两层 API：

```csharp
// 默认层 — 简单直观
var world = new World();
world.Create(new Position(1, 2), new Velocity(3, 4));
foreach (var entity in world.Query(new QueryDescription().With<Position>().With<Velocity>()))
    world.Set(entity, new Position(...));

// 底层 — 零开销 chunk/span 遍历
var query = world.Query(new QueryDescription().With<Position>().With<Velocity>());
foreach (var chunk in query.GetChunks())
{
    var positions = chunk.GetSpan<Position>();
    var velocities = chunk.GetSpan<Velocity>();
    for (int i = 0; i < positions.Length; i++)
        total += positions[i].X + velocities[i].Y;
}
```

### 4. 确定性与可验证

- **确定性 Entity ID** — 顺序分配 + LIFO 回收 + Replay 时 ID 分配器一致性校验
- **1000 帧模糊测试** — 已验证跨 World 回放一致性
- **WorldSnapshot** — 完整二进制存档，支持存档、断线重连、状态同步

---

## Friflo 的优势

公平起见，Friflo 在以下方面领先：

| Friflo 优势 | 原因 |
|---|---|
| **Archetype 切换**（S8）、**跨实体跟随**（S12）更快 | 见 `kb-ecs-comparison.md` 同场景记录 |
| **不需要 World 引用即可访问组件** | Entity 携带 Store 引用（16 bytes vs MiniArch 8 bytes） |
| **更成熟的生态** | NuGet 包、文档、社区 |

MiniArch 的差异化在帧同步原生支持（FrameDelta、Replay、原地回滚、二进制快照），不是全面的吞吐领先。

---

## 适用场景

| 场景 | 推荐引擎 |
|---|---|
| **帧同步联机游戏** | **MiniArch（唯一内置支持）** |
| **状态同步 + 回滚** | **MiniArch（Clone + Replay）** |
| 纯 command buffer 吞吐 | MiniArch / Friflo（游戏稳态场景持平或 MiniArch 略快，见基准 §1） |
| 纯创建/销毁密集型 | MiniArch / Friflo |
| Archetype 切换 / 跨实体查找密集型 | Friflo（S8 / S12） |
| 简单 ECS 项目 | DefaultEcs（最轻量） |
