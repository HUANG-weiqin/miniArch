---
title: GameTickSim Scenarios
module: GameTickSim.Perf
description: GameTickSim isolated scenario benchmarks and BulletHell workload design rules
updated: 2026-12-13
---
# GameTickSim Scenarios

## 这个模块是干什么的

- 这个模块负责：
  - 用固定时长场景对比 MiniArch、DefaultEcs、Arch 的 tick 吞吐、GC 和堆稳定性。
  - 保留从纯迭代、结构变化到 BulletHell 的逐级压力场景。
  - 用 BulletHell 系列模拟高频 create/destroy、query scan、archetype fragmentation 和复杂游戏逻辑。
- 这个模块不负责：
  - 证明 ECS core 行为正确；行为正确性仍由 `tests/MiniArch.Tests` 负责。
  - 替代专项 microbenchmark；结构变化、query、command buffer 仍应在各自 benchmark 中独立测量。

## 架构

- 核心组成：
  - `tools/perf/GameTickSim.Perf/ScenarioBenchmark.cs`：`RunAll` 注册孤立场景，并按 MiniArch、DefaultEcs、Arch 三方同构执行。
  - `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/GameTickComponents.cs`：三方 benchmark 共享组件定义，避免输入结构不一致。
  - `--scenarios` 中只有 K/L 的 `MeasureTimed` 预热 2 秒、计时 20 秒。其余 `Measure` 预热 20 tick 后跑固定 1000 或 2000 tick。两者 GC 统计含计时后强制回收。
  - `Program.cs` 无参数入口使用固定 20 tick warmup（`GameTickScenario.cs:7`），不经过 `MeasureTimed` 的秒级 warmup。
- 数据流 / 控制流：
  - `Program.cs --scenarios <name>` 进入 `ScenarioBenchmark.RunAll`。
  - 每个场景内部创建三套 world，用同一随机种子生成同构实体流。
  - BulletHell 场景通常按 move/create/buff 或 AI/collision scan/destroy apply 分阶段累积耗时。

### 2026-12-13 混合帧与内存复核

- `4e19021`，Ryzen 7 5700X3D，Windows，.NET SDK 8.0.428 / 运行时 8.0.34，Arch 2.1.0、DefaultEcs 0.17.2。`dotnet run -c Release --project tools/perf/GameTickSim.Perf`，3 进程各按 MiniArch → DefaultEcs → Arch，20 tick 预热、5 s 计时（含每 10 tick 打印）。50,000 实体混合帧 ticks/s 中位数（范围）：MiniArch 1,108（1,101–1,111），DefaultEcs 239.8（218–241），Arch 497.3（495–503）。无参数模式的主池每 tick 随机换掉 1,500 个实体，新实体只有 Position、Health；帧组成随时间变化，不能视为初始复杂世界的恒定负载。
- MiniArch 和 Arch 三轮都报 `WARN`（GC 后堆相较第 20 tick 分别多 1,161.5、1,822.0 KB，阈值 1024 KB）。另在独立进程复用同一工厂、Initialize 和 ExecuteTick，按 20/200/1000/2000/4000/6000/8000 tick 强制 GC 后取样，三库 live 始终 50,000。MiniArch 第 200 tick 起各点均为 13,451,240 B，Arch 变化仅 64 B。第 200 tick 以后计时循环当前线程分配 MiniArch / Arch 均 0 B/tick，DefaultEcs 192,000 B/tick。支持前期扩容后持平，不是长期泄漏证明。日志 `artifacts/cross-4e19021/gts-{1..3}.log`、`heap.csv`。
- **原版 `--scenarios` 在 I-SparseQuery 初始化中断**：`Random(42).Next(50000)` 有放回抽样，重复给 id 9335 Add 同一组件。MiniArch 拒绝重复 Add 是正确行为。隔离复测仅在计时外将 0..49999 用 `new Random(42).Shuffle` 洗牌，三库共用前 500 个不同下标；未改仓库中的 runner。L-BulletHellBuffs 在遍历中做结构操作，违反 MiniArch 借用约束，不能作为严格等价对照。

隔离副本一次完整 `--scenarios`，单位为各场景轮/s，未做多轮统计（`artifacts/cross-4e19021/isolated-fixed.log`）。Arch 在 A/B/F/G1/G2/H/I 的迭代与查询领先，DefaultEcs 在 C 的增删领先，MiniArch 在 J/D/E/K 领先。A 是 3D 位置更新并累加，不同于 `FrifloGameScenarios` S1 的只读扫描；I 计时极短，L 仅作诊断。

| 场景 | MiniArch | DefaultEcs | Arch |
|---|---:|---:|---:|
| A-PureIteration | 8,440.5 | 4,973.8 | 10,342.2 |
| B-WideSingleComponent | 14,362.7 | 9,648.7 | 17,689.2 |
| F-MultiArchetypeIteration | 14,610.9 | 9,665.3 | 19,641.8 |
| G1-FragBaseline | 8,762.9 | 5,081.6 | 10,055.7 |
| G2-FragAftermath | 8,959.6 | 5,028.2 | 10,372.9 |
| H-MultiComponentJoin | 5,798.8 | 3,109.4 | 7,962.8 |
| I-SparseQuery | 278,458.5 | 177,215.4 | 297,473.0 |
| C-StructuralAddRemove | 2,134.1 | 2,228.8 | 730.6 |
| J-EntityCreationBurst | 3,686.2 | 1,640.2 | 1,534.5 |
| D-MassCreateDestroy | 3,805.0 | 1,308.7 | 1,996.7 |
| E-MixedFullTick | 1,152.3 | 216.9 | 515.3 |
| K-BulletHell | 8,649.7 | 2,159.9 | 6,617.8 |
| L-BulletHellBuffs | 7,555.5 | 2,318.9 | 4,804.2 |

K 的分阶段累计含预热：MiniArch 在 Create / DestroyApply 上占 24.0% / 17.4%，Arch 为 36.8% / 27.3%；MiniArch 的 Iterate 占比更高（24.7% vs 12.4%）。不能仅凭合计吞吐断言每阶段都更快。

## 决策

- BulletHell 系列保留逐级载荷：
  - `K-BulletHell` 测高频创建、移动、碰撞扫描和销毁。
  - `L-BulletHellBuffs` 在 K 的基础上测 buff 结构性 Add/Remove 和 archetype fragmentation。
- 三方实现优先保持输入结构一致；允许 API 形态不同，但随机调用顺序、创建数量和组件组合应尽量对齐。

## 认知模型

- 理解这个模块时，应该把它看成：
  - 一个越来越接近真实游戏 tick 的压力阶梯，而不是单一 benchmark。
- 这个模块里最重要的抽象是：
  - 同构 workload：三方 ECS 必须吃同一类实体、组件和系统顺序。
  - 阶段分解：用 phase breakdown 判断瓶颈来自 iterate、create、buff、collision scan 还是 destroy apply。
- 常见误解：
  - 只看总 ops/s 就能定位问题。BulletHell 场景必须看 phase breakdown，否则 create、scan、buff 可能互相掩盖。
  - buff timer 可以共用一个组件。多状态同时存在时，共用 timer 会导致移除错误或禁止组合。

## 入口

- 第一次读或加功能，先看：
  - `tools/perf/GameTickSim.Perf/ScenarioBenchmark.cs`：场景注册、三方实现和 phase breakdown 都在这里。
  - `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/GameTickComponents.cs`：新增场景组件必须先在共享组件项目里定义。
  - `tools/perf/GameTickSim.Perf/Program.cs`：`--scenarios` 单场景入口。
- 修 bug，先看：
  - `RunBulletHell`、`RunBulletHellBuffs`：BulletHell 系列应先确认 query 选择是否互相污染。
  - `MeasureTimed`：确认测量时长、warmup 和 GC 口径是否符合当前结论。

## 坑点

- 历史上容易出问题的地方：
  - 给 player bullet 也加 `Damage` 后，enemy bullet query `With<Position>().With<Damage>()` 会误扫 player bullet。
  - 多状态共用 `StatusTimer` 会让一个状态过期时移除其他状态需要的 timer。
  - 在扫描 query 时立即 Destroy 会破坏遍历，BulletHell 系列应继续使用 scratch buffer 先收集后应用。
- 容易误判的地方：
  - `RunAll` 打印的 `GameTickData.DurationSeconds` 是全局提示；孤立场景内部可能传自己的 `durationSeconds` 给 `MeasureTimed`。
  - DefaultEcs 没有 phase breakdown，不代表没有执行相同逻辑；目前只给 MiniArch 和 Arch 打印分阶段数据。
- 改这里时要特别小心：
  - 新增场景后必须同步 `RunAll` 场景数组和 `PrintSummary` 的 `scenarioNames`，否则全量 summary 索引会错位。
  - 所有性能测量使用 `-c Release`，不要用 Debug 结果判断 ECS 性能。
