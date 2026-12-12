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
| **多帧跨 World 模糊重放测试** | ✅ **独有** | ❌ | ❌ | ❌ |
| **性能** | | | | |
| **CommandStream**（字节流录制） | ✅ **独有** | ❌ | ❌ | ❌ |

## 基准测试（公平对比）

每节注明产生数据的 harness（均在 `tools/perf/` 下），所有引擎执行相同的工作量，使用 Release 编译。15 场景跨库对比的版本化记录（日期、库版本、环境、原始结果）只保存在 [`.knowledge/kb-ecs-comparison.md`](../.knowledge/kb-ecs-comparison.md)，这里不复制其数字。

### 1. CommandStream 游戏稳态场景（MiniArch vs Friflo）

三种拟真游戏负载（`tools/perf/CommandBufferGame.Perf`，`--warmup 3 --measure 10`）：

> **测试环境：** AMD Ryzen 7 5700X3D (8C/16T), Windows 11, .NET SDK 8.0.428 / 运行时 8.0.34, Friflo.Engine.ECS 3.6.0；2026-12-06，MiniArch main `fd41789`。`-c Release --warmup 3 --measure 10`，5 轮，每轮同一进程内两方各跑一次；表中为 5 轮均值，括号为 5 轮极差。

| 场景 | **MiniArch CommandStream** | Friflo | Stream vs Friflo |
|---|---|---|---|
| SteadyCombat（20K 角色 + 8K 弹幕） | **4,668** t/s（4,155–5,049） | 3,600（3,450–3,774） | **+30%** |
| ParticleStorm（4K/帧 粒子创建销毁） | **3,385** t/s（3,121–3,487） | 1,650（1,567–1,713） | **+105%** |
| HeroLight（1K 角色，轻量请求） | **519,486** t/s（489,019–571,679） | 309,441（261,734–341,511） | **+68%** |

三个场景中两库的 5 轮区间都互不重叠，建实体和销毁越多（ParticleStorm）差距越大。与 2026-12-02 那轮相比两方绝对值都降了约 4–15%，本轮未做 A/B，不把这个变化归因于代码。

### 2. 15 游戏场景全面对比（MiniArch vs Friflo vs Arch）

即时 API 调用（非延迟路径）的 15 个场景由 `tools/perf/FrifloGameScenarios.Perf` 测量，最新两轮（2026-12-06，含库版本、硬件与读数边界）见 [`kb-ecs-comparison.md`](../.knowledge/kb-ecs-comparison.md)。各库各有强项，MiniArch 不是全面领先；两轮里稳定落后的只有 S12（跨实体跟随），S8 两方持平；S14–S16 那组本轮不稳定，不作结论；S15 是 MiniArch 顺序版本对他方并行版本，不是同策略比较。

### 3. 内存稳定性（Hero 管道回归门禁）

`tools/perf/HeroComing.Perf` 是单库架构回归门禁，不是跨库对比；当前 baseline、吞吐阈值与内存/GC 判据见 [`kb-hero-pipeline-regression.md`](../.knowledge/kb-hero-pipeline-regression.md)。

### 4. BDN 统计基准：MixedLoad Archetype Scaling 矩阵

使用 BenchmarkDotNet `[Params]` 机制，单次运行覆盖 1/4/8/16 archetype × 5 引擎变体（20 个 benchmark），自动输出 Mean / Error (99.9% CI) / StdDev / Allocated。

> **测试环境：** AMD Ryzen 7 5700X3D (8C/16T), Windows 11, .NET SDK 8.0.428 / 运行时 8.0.34, BenchmarkDotNet v0.14.0；2026-12-06，MiniArch main `fd41789`。`dotnet run -c Release --project tools/perf/S10Simd.Perf`，BDN 默认 Job，**单次运行**（BDN 报告里的 CPU 名为 "Unknown processor"，CPU 型号取自系统信息）。
>
> **场景设计：** 15K 实体，每帧 create 200 + structural change 20（Burning Add/Remove toggle）+ 2 个 chunk 级查询 + destroy 200。所有引擎使用各自的标准 chunk 遍历 API（公平对比，非不对称最快路径）。SIMD 变体使用 `Vector256<int>` + `MemoryMarshal.Cast` 手写向量化。源码：`tools/perf/S10Simd.Perf/`。

| 引擎 | 1 arch | 4 arch | 8 arch | 16 arch | 退化 (1→16) |
|---|---:|---:|---:|---:|---:|
| **MiniArch SIMD** | **37.06** | **40.08** | **41.56** | **45.11** | +22% |
| MiniArch Scalar | 62.96 | 59.57 | 68.41 | 72.13 | +15% |
| Friflo SIMD | 45.69 | 46.02 | 53.62 | 59.91 | +31% |
| Friflo Scalar | 64.59 | 69.44 | 70.11 | 74.98 | +16% |
| Arch Scalar | 77.92 | 83.82 | 81.57 | 90.94 | +17% |

（μs/帧，Error（99.9% CI 半宽）±0.62~2.94 μs，全部 Allocated 为 0）

**关键发现：**

1. **MiniArch SIMD 在每个 archetype 数下都最快**——16 archetype 时 45.11 μs vs Friflo SIMD 59.91 μs（**快 25%**，99.9% CI 不重叠）；1 archetype 时 37.06 vs 45.69（快 19%）。

2. **Scalar 对 Friflo 基本持平**：1 / 8 / 16 archetype 下两者 CI 重叠（差 2–4%）；只有 4 archetype（59.57 vs 69.44，快 14%）CI 不重叠。单看 scalar 不足以下"MiniArch 更快"的结论。

3. **扩展性**：16 archetype 相对 1 archetype，MiniArch SIMD 退化 +22%，Friflo SIMD +31%，两个 scalar 与 Arch 在 +15–17% 之间。MiniArch SIMD 的退化主要出现在 8→16（+9%）；1→4 为 +8%，也不是零退化。

4. **BDN 警告**：MiniArch Scalar 与 Friflo Scalar 的分布被 BDN 判为多峰（`MultimodalDistribution`），这两行的 Error 不能直接当作正态 CI 读。

5. **统计来源**：BDN 给出 99.9% CI、离群值处理与字节级分配；本页只有一次运行，没有跨日或跨机器重复，结论仅限于 2026-12-06 这一轮。与旧表（无日期、.NET 8.0.28）的绝对值不再可比，已整体替换。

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

### 2. 简洁、完整的 API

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

### 3. 确定性与可验证

- **确定性 Entity ID** — 顺序分配 + LIFO 回收 + Replay 时 ID 分配器一致性校验
- **1000 帧模糊测试** — 已验证跨 World 回放一致性
- **WorldSnapshot** — v5 规范化存档；[独立的锁步检查点](api.md#catching-up-a-replica)保留物理行序，供重连副本加载和追帧。传输、输入历史与玩家管理由应用负责

---

## Friflo 的优势

公平起见，Friflo 在以下方面领先：

| Friflo 优势 | 原因 |
|---|---|
| **跨实体跟随**（S12）更快（两轮一致） | 见 `kb-ecs-comparison.md` 同场景记录 |
| **不需要 World 引用即可访问组件** | Entity 携带 Store 引用（16 bytes vs MiniArch 8 bytes） |
| **更成熟的生态** | NuGet 包、文档、社区 |

MiniArch 的差异化在帧同步原生支持（FrameDelta、Replay、原地回滚、二进制快照），不是全面的吞吐领先。

---

## 适用场景

| 场景 | 推荐引擎 |
|---|---|
| **帧同步联机游戏** | **MiniArch（唯一内置支持）** |
| **状态同步 + 回滚** | **MiniArch（Clone + Replay）** |
| 纯 command buffer 吞吐 | MiniArch（CommandStream 稳态场景快 30–105%，见基准 §1） |
| 纯创建/销毁密集型 | MiniArch（ParticleStorm 约 2×，见基准 §1） |
| 跨实体查找密集型 | Friflo（S12）；Archetype 切换（S8）两方持平 |
| 简单 ECS 项目 | DefaultEcs（最轻量） |
