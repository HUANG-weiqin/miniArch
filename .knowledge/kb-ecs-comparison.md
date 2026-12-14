---
title: 跨 ECS 性能对比
module: MiniArch.Benchmarks
description: 版本化记录 MiniArch 与 Friflo、Arch、DefaultEcs 的场景测量；区分当前结果、历史数据与可比性限制
updated: 2026-12-13
---
# 跨 ECS 性能对比

## 这个模块是干什么的

- 记录同一 harness、同一场景内的跨库测量，不把不同工具或日期的数据混算。
- 各库各有强项，不能概括 MiniArch 全面领先。先列 2026-12-06 的两轮完整结果（当前结果），再保留 2026-10-10 的 S14 与完整一轮作为历史；这些数据不是稳定收益保证，也不是受控 A/B，同一单元格两轮之间可差 20–50%。
- `HeroComing.Perf` 是单库架构门禁，不是跨库比较；其结果见 `kb-hero-pipeline-regression.md`、`kb-safety-proof.md`。
- **本页是 15 场景（`FrifloGameScenarios.Perf`）跨库数字唯一的版本化来源**（2026-11-30）：`README.md` 与 `docs/comparison.md` §2 不再复制这些数字，只链接这里（无仓库 harness 能复现的 +27-65% Set-heavy、12-48%、PhaseProfile 表等已删除）。`docs/comparison.md` 另有两组跨库数字不在本页：§1 `CommandBufferGame.Perf` 稳态 tick（MiniArch CommandStream vs Friflo，背景见 `kb-commandstream-game-perf.md`）与 §4 `S10Simd.Perf` BDN 矩阵（MiniArch/Friflo 标量+SIMD 与 Arch 标量，1/4/8/16 原型）。新增一轮记录时必须同时写日期、各库版本、机器/SDK 环境与 harness（项目路径 + 参数）。

## 架构

### 轮换执行顺序的短测（2026-12-13，`4e19021`）

**结论**：在本轮 S1–S13 里，MiniArch 对 Friflo 有 10 项中位数高出 5% 以上，另 3 项在 ±2% 内；S12 这次三轮均领先。对 Arch 这 13 项中位数均较高，但并非所有迭代负载都领先，见 `kb-gameticksim-scenarios.md`。命令流整帧另看 `kb-commandstream-game-perf.md`。不要与 12-06 的长测混算。

- Windows x64，Ryzen 7 5700X3D 8C/16T，SDK 8.0.428 / .NET 8.0.34，Release，Friflo.Engine.ECS 3.6.0、Arch 2.1.0。独立驱动直接引用 `tools/perf/FrifloGameScenarios.Perf` 的场景类，不改 `RunIteration`。3 个独立进程，按 MiniArch/Friflo/Arch、Friflo/Arch/MiniArch、Arch/MiniArch/Friflo 轮换，未绑核，构造在外。每格预热 1.5 s、强制 GC、计时 2.5 s，记录总和、轮数、进程分配与 GC，库间强制 GC。非默认 10+10 秒。驱动 `artifacts/cross-4e19021/harness/Program.cs` 与 `fgs.csv` 仅本机保留。
- 单位：场景轮/s，中位数（最小–最大）；末两列按中位数相除减一。S1–S13 各轮三库计时窗口分配 0 B，GC 0/0/0。5% 仅为展示分组，不是显著性检验。

| 场景 | MiniArch | Friflo | Arch | 对 Friflo | 对 Arch |
|---|---:|---:|---:|---:|---:|
| S1-BulletHell | 20,128（20,012–20,212） | 19,826（19,775–19,882） | 18,054（17,811–18,282） | +1.5% | +11.5% |
| S2-MMOZone | 66,023（65,935–66,735） | 65,481（64,682–65,866） | 59,066（58,496–59,235） | +0.8% | +11.8% |
| S3-WaveSpawner | 13,251（13,246–13,280） | 8,839（8,836–8,885） | 8,338（8,312–8,383） | +49.9% | +58.9% |
| S4-BuffSystem | 8,940（8,919–9,016） | 7,035（6,833–7,037） | 5,263（5,241–5,316） | +27.1% | +69.9% |
| S5-FullGameLoop | 29,261（28,538–29,696） | 26,426（25,596–26,831） | 26,925（26,912–27,385） | +10.7% | +8.7% |
| S6-RPGStats | 32,979（32,521–33,058） | 27,283（24,867–27,871） | 30,173（28,676–30,198） | +20.9% | +9.3% |
| S7-ConditionalEffects | 99,985（98,917–100,279） | 61,051（60,321–78,401） | 69,444（69,311–72,769） | +63.8% | +44.0% |
| S8-AIStateMachine | 1,643（1,643–1,646） | 1,486（1,482–1,489） | 1,002（972–1,015） | +10.5% | +63.9% |
| S9-TeamAlternation | 66,321（66,055–66,693） | 66,452（66,441–66,590） | 59,389（58,554–59,745） | -0.2% | +11.7% |
| S10-MixedLoad | 43,307（42,598–43,343） | 31,900（31,280–32,540） | 28,758（28,183–28,871） | +35.8% | +50.6% |
| S11-RandomEntityAccess | 14,714（14,602–14,821） | 9,271（9,147–9,369） | 9,965（9,930–9,989） | +58.7% | +47.7% |
| S12-FollowTheLeader | 15,552（15,294–15,556） | 14,120（14,061–14,207） | 9,231（9,050–9,320） | +10.1% | +68.5% |
| S13-FragmentedQueries | 32,432（32,424–33,155） | 30,763（30,510–30,791） | 25,980（25,590–26,417） | +5.4% | +24.8% |
| S14-ParallelBulletHell | 46,960（44,347–47,180） | 37,012（35,299–44,511） | 35,586（32,826–35,995） | +26.9% | +32.0% |

- **S11 公平性复核**：原版每轮在 3 万实体中随机更新 2000 次 Health 和 Position，再全表求和；MiniArch 和 Arch 走两次 ref，Friflo 却先按值读再 `AddComponent` 写回。Friflo 3.6.0 的 `Entity.GetComponent<T>()` 实际返回 ref。额外一组将 Friflo 改为两次 `ref var x = ref e.GetComponent<T>()` 原地修改，达 13,798 轮/s；此时原 MiniArch 两次 GetRef 的优势为 **+6.6%** 而非 +58.7%。MiniArch 同实体改为一次 `Access` 后取两列为 16,250 轮/s（对 Friflo ref +17.8%）。独立 512 轮中五种实现逐轮返回值一致；补测不替换原表。
- S12 为 2 万 follower 读 100 个 leader，并非随机一对一。另用原版入口 `dotnet run -c Release --project tools/perf/FrifloGameScenarios.Perf -- S12-FollowTheLeader` 单独复核一次（每库 10 s 预热、10 s 计时）。MiniArch / Friflo / Arch 为 15,292.5 / 14,103.5 / 9,386.3 轮/s，MiniArch 对 Friflo +8.4%，三方均为 0 B；未计入短测中位数。不能据此把 12-06 到本次的变化归因于特定提交。S13 为 3 万实体、约 70 个原型上的三种查询。
- S14 是不同并行调度器的结果，不算入上述 13 项；2.5 秒窗口内 MiniArch 0–64 B、Friflo 0 B、Arch 约 493–547 MB（9–10 次 Gen0，含 `Parallel.For`）。S15 顺序对并行，S16 只有 MiniArch 使用倾斜分布，不排名。并行数值仅本轮观察，不外推到其他硬件。

### 完整 FrifloGameScenarios 两轮（2026-12-06，历史长测）

- 结论：S1–S13 里只有 **S12 跨实体跟随** 两轮都落后 Friflo（−18% / −10%）。**S8 Archetype 切换两方持平**（−3% / 0%）：12-02 单轮的 +11% 与 10-10 的 −7.9% 都没有复现，不再列为 Friflo 优势。S3、S4、S11 两轮都领先 Friflo；S6、S7、S10、S13 同号但两轮幅度差别很大。S1、S2、S5、S9 两轮符号相反，只能读作噪声。
- S14–S16 本轮**不作跨库结论**：MiniArch S14 两轮很接近（40,627 / 40,108），但 Friflo S14 为 22,096 / 13,994；S15 两库两轮都相差 1.5 倍以上；S16 连 MiniArch 自身都没有复现（33,429 / 16,221），Friflo 行为 856 / 2,435。因此本页不引用这三个场景的比值。11-30 记录的 MiniArch 行 4× 分区收益（见下方“决策”）只是当时的单轮数字，本轮未复现。
- 单元格噪声大：两轮相隔约 20 分钟，同一单元格可差 20–50%，比值也可能翻号。引用任何一个数字都应同时看两轮，不要只取一轮。

（ops/s，两轮均值。最后两列是 MiniArch 对该库的比值，格式为“第 1 轮 / 第 2 轮”。）

| 场景 | MiniArch | Friflo | Arch | Mini vs Friflo（第 1 / 2 轮） | Mini vs Arch（第 1 / 2 轮） |
|---|---:|---:|---:|---:|---:|
| S1 BulletHell | 15,010 | 16,936 | 14,743 | −24% / +1% | −8% / +11% |
| S2 MMOZone | 58,905 | 59,620 | 55,172 | −9% / +6% | −3% / +17% |
| S3 WaveSpawner | 12,067 | 7,681 | 7,896 | +57% / +57% | +61% / +45% |
| S4 BuffSystem | 7,748 | 6,558 | 4,855 | +22% / +14% | +70% / +51% |
| S5 FullGameLoop | 22,100 | 24,557 | 25,036 | −21% / 0% | −20% / −4% |
| S6 RPGStats | 26,817 | 24,210 | 28,585 | +4% / +17% | −12% / 0% |
| S7 ConditionalEffects | 83,544 | 75,049 | 70,253 | +5% / +18% | +12% / +25% |
| S8 AIStateMachine | 1,433 | 1,457 | 955 | −3% / 0% | +49% / +51% |
| S9 TeamAlternation | 63,767 | 62,486 | 56,171 | +7% / −3% | +19% / +8% |
| S10 MixedLoad | 36,939 | 30,138 | 26,661 | +11% / +34% | +27% / +50% |
| S11 RandomEntityAccess | 12,909 | 9,391 | 9,475 | +35% / +39% | +34% / +38% |
| S12 FollowTheLeader | 11,413 | 13,280 | 9,059 | −18% / −10% | +25% / +27% |
| S13 FragmentedQueries | 30,687 | 29,245 | 25,469 | +6% / +4% | +22% / +19% |

S14–S16 原始两轮值（仅供追溯，不作比值结论）：

| 场景 | 轮次 | MiniArch | Friflo | Arch |
|---|---|---:|---:|---:|
| S14 ParallelBulletHell | 1 / 2 | 40,627 / 40,108 | 22,096 / 13,994 | 33,289 / 32,332 |
| S15 SeqBeatPar（MiniArch 顺序 vs 他方并行） | 1 / 2 | 7,647 / 8,768 | 21,729 / 31,784 | 27,798 / 31,708 |
| S16 ParallelSkew（只有 MiniArch 行为倾斜负载） | 1 / 2 | 33,429 / 16,221 | 856 / 2,435 | 32,008 / 33,025 |

- 分配：S1–S13 三库两轮 GC 均为 0/0/0、分配 0 B。S14–S16 的 Arch 每轮 23–30 次 gen0、约 1.2–1.5 GB；MiniArch S14 为 0 B，S15 为 0–64 B，S16 为 64–128 B（测量窗口内的总量）；Friflo 为 0 B。
- 环境：AMD Ryzen 7 5700X3D（8C/16T），.NET SDK 8.0.428，Release，默认参数（每库每场景预热 10 s、测量 10 s，MiniArch → Friflo → Arch 顺序）。MiniArch main `fd41789`，Friflo 3.6.0，Arch 2.1.0。第 1 轮约 03:45–04:01，第 2 轮约 04:19–04:43（本地时间）。第 2 轮 CPU logger（`artifacts/perf-20261206/load-r2.log`）显示其他进程合计通常 <5%，并行段 FGS 占满核心时其他进程约 3%；第 1 轮没有 logger 数据，无法确认当时负载。原始输出：`artifacts/perf-20261206/friflo-scenarios.log`、`friflo-scenarios-r2.log`（gitignored，本地保留）。
- 2026-12-02 单轮（main `9b45a74`）的原表已删除，可从本页 2026-12-06 之前的 git 历史取回。其中 S3 +44%、S7 +47%、S11 +43%、S8 +11% 的幅度与本轮两轮不一致，不再引用。

### S12 的目标复用率（2026-12-12，MiniArch 单库探针）

S12 只测了每个 leader 被读 200 次的情况，不代表随机一对一读取。若位置在消费期间只读，按已有的稠密 `LeaderIdx` 每轮把所有目标 `Get<Position>` 到复用数组，比每个 follower 都 `GetRef` 更快；**顺序一对一时反而变慢**。这是应用层策略，不替换跨库基准，不支持新增通用缓存。

- 仓内复测：`FrifloGameScenarios.Perf -- --leader-projection`，20k follower，Release 交错 9 轮取中位数；每帧计入投影重建、读取、leader 更新与下游遍历。15 组各校验最初 8 帧，稳态当前线程 0 B。代码示例见 `docs/examples.md` §28。
- 100 目标时 modulo 逐个读 → 投影读 92.15 → 22.54 µs/帧（4.09×），shuffled / skewed 为 3.92× / 4.04×；20k 目标时分别 0.82× / 1.67× / 1.57×，分布和复用率都重要。有效前提：映射已知、目标都有效、消费时不交错写；若需另建索引或刷新目标，必须重新计总成本。

### 并行零分配修复后的 S14（2026-10-10，历史）

- MiniArch 实现提交 `eed7b02`；实际运行原 `MiniParallelBulletHell` / Friflo / Arch 场景，不是相似探针。保持每库构造在外、10 秒预热、10 秒计时、MiniArch → Friflo → Arch 顺序及既有包版本。
- harness 新增 `GC.GetTotalAllocatedBytes(true)` 计时窗前后差值；计时停止后取计数，输出/结果字符串在度量外。下面是原始全线程总字节，没有减控制组或四舍五入成 0。

| 引擎 | 轮/s | GC Gen0/1/2 | 测量窗分配 B |
|---|---:|---|---:|
| MiniArch（修复后） | 26384.7 | 0/0/0 | 0 |
| Friflo 3.6.0 | 9482.8 | 0/0/0 | 0 |
| Arch 2.1.0 | 32002.2 | 28/0/0 | 1435565192 |

**边界**：这里验证了 MiniArch 真正 S14 的稳态零分配；不是吞吐提速声明。此前单轮 MiniArch 为 30132.9 轮/s，本轮低约 12.4%；Friflo 本轮也明显低于此前。时间窗口不同，前后 750ms 采样仍见 node、Chrome、claude 等活动，没有全程无干扰证明；不可把这两轮直接当作稳定回归/收益或跨库排名。分区策略仍不同，见下方“决策”。

**最终门禁**：Release solution build 0 warnings/errors；MiniArch.Tests 1115/1115、HeroPipeline.Tests 7/7，无 skip；单 CPU 的并行 focused 39/39；HeroComing check-baseline Movement 2104.4 / Attack 1107.2 轮/s、memory OK、exit 0，阈值及 baseline 未改。机制、初始化排除项与独立 10K/20K 字节探针见 `kb-parallel-query.md`。

**证据**：23:50:28–23:53:13 Europe/Paris，`artifacts/parallel-zeroalloc-20261010/final/` 的 `s14.log`、`tests*.log`、`hero.log`、`exits.log`、环境及前后 CPU 日志。实际 S14 的 build/run 与 Hero 均显式 `-c Release`，完整运行 exit 0。

### 修复前完整 FrifloGameScenarios 复测（2026-10-10，历史）

- 入口：`tools/perf/FrifloGameScenarios.Perf`；MiniArch runtime `393ca72`（测量 HEAD `2e342c8`，本组数据记录提交 `c37adb0`），Friflo **3.6.0**、Arch **2.1.0**，不是对竞品最新版本的声明。
- AMD Ryzen 7 5700X3D（8 核 / 16 逻辑 CPU）、.NET SDK 8.0.425。Release build 0 warnings / 0 errors；默认完整一轮 **15 场景 × 3 库**，45 项齐全，结束标记存在、exit 0，无运行异常。
- 每个实例先构造，再预热 10 秒、强制 GC，随后测量 10 秒 `RunIteration()`；各场景固定 **MiniArch → Friflo → Arch**，库间强制 GC。不是随机顺序或多轮统计；构造成本不在吞吐内。

单位为各场景的 **轮/s**（程序列名 `Ops/s`），不是底层 entity 操作数。末列按 `MiniArch / Friflo - 1` 计算。

| 场景 | MiniArch | Friflo | Arch | Mini vs Friflo |
|---|---:|---:|---:|---:|
| S1 BulletHell | 19311.5 | 18420.1 | 16296.8 | +4.8% |
| S2 MMOZone | 57921.5 | 60612.1 | 52153.2 | -4.4% |
| S3 WaveSpawner | 9864.6 | 8363.9 | 7901.4 | +17.9% |
| S4 BuffSystem | 6546.0 | 6703.2 | 4928.3 | -2.3% |
| S5 FullGameLoop | 24275.9 | 25372.1 | 24651.0 | -4.3% |
| S6 RPGStats | 26325.3 | 21628.4 | 26029.1 | +21.7% |
| S7 ConditionalEffects | 72724.1 | 72602.9 | 68865.9 | +0.2% |
| S8 AIStateMachine | 1287.9 | 1397.8 | 928.7 | -7.9% |
| S9 TeamAlternation | 64006.1 | 61096.3 | 54990.2 | +4.8% |
| S10 MixedLoad | 35893.0 | 30337.1 | 23849.1 | +18.3% |
| S11 RandomEntityAccess | 11647.9 | 9205.3 | 9774.2 | +26.5% |
| S12 FollowTheLeader | 9836.1 | 13347.6 | 8343.6 | -26.3% |
| S13 FragmentedQueries | 29988.3 | 27799.7 | 24043.3 | +7.9% |
| S14 ParallelBulletHell | 30132.9 | 24147.4 | 30916.9 | +24.8% |
| S15 SeqBeatPar（顺序 vs 并行） | 8147.8 | 22123.9 | 32959.5 | -63.2% |

**读数**：以同场景 Friflo 为参照，常规 S1–S13 有 5 项差异 >+5%、2 项差异 <-5%，其余 6 项在 ±5% 内；这里的 5% 只是展示区间，不是显著性阈值。最明显弱项是 S12 跨实体跟随，其次 S8 状态切换。S15 必须按下节的策略差异解读，名字不代表本轮顺序版本获胜。

**GC**：S1–S13 三库测量窗口均为 `0/0/0`。S14 MiniArch `26/0/0`、Friflo `0/0/0`、Arch `27/0/0`；S15 分别 `0/0/0`、`0/0/0`、`29/0/0`。没有采集分配字节数或长期 heap 曲线，不据此声称零分配、无泄漏或确定性内存占用。

**环境与证据**：22:39–22:54 Europe/Paris；前后采样仍见 Chrome、claude 等活动，开始前见约 99% 单逻辑 CPU 的 dotnet 活动，未确定来源。没有全程 CPU 跟踪，也不覆盖不可读取 CPU 的受保护进程，不能称全机无干扰。完整原始结果、构建/环境/CPU 日志及 `metrics.json` 在本地 `artifacts/flat-command-20261010/friflo-2235/`；原始负载、依赖版本和 Hero baseline 均未改。

### 历史页内记录（本轮未复测）

以下旧数字与机制解释仅保留为历史参考，不代表当前源码语义、当前性能保证或上述新数据的归因。

#### 正常负载（~50K 实体，无额外结构操作）

| 指标 | MiniArch | Arch | DefaultEcs |
|---|---|---|---|
| 吞吐量 (rounds/s) | **496** | 386 | 96 |
| 堆内存/tick | **0–3.6 KB** | 1.5–16 KB | ≥6 MB (GC Gen0) |
| 内存波动 | **无** | 持续增长 | 锯齿形 GC 抖动 |

#### 结构操作压测

| 结构 ops/tick | MiniArch | Arch | vs Arch | DefaultEcs | vs DefaultEcs |
|---|---|---|---|---|---|
| 40K | **379** | 329 | +15% | 73 | +416% |
| 640K | **28** | 24 | +17% | 5.1 | +444% |
| 10.24M | **1.1** | 1.1 | +2% | 0.19 | +490% |

MiniArch 全程堆内存 delta <4KB，零 GC；Arch 在 5.12M ops 时堆内存飙至 1GB。

#### GameTickSim 13 场景

- MiniArch 在结构变更频繁的混合负载中领先（E-MixedFullTick +22% vs Arch）
- Arch 曾是迭代主导负载的领先者（旧版 K-BulletHell），但 **Archetype 扁平化后 MiniArch 反超 Arch +45~47%**（每 tick 200 实体创建 + 200 毁灭 + 15-30K 运动迭代 + 碰撞扫描，2026-07 实测 GameTickSim vs Arch 基线）
- 实测验证：`GetChunks() + GetSpan<T>()` vs `EachSpan<T>` 在 K-BulletHell 下性能差距在 0.2% 噪声内，说明 `EachSpan` 的 ref struct 包装已被 JIT 完全内联消除

#### 历史机制解释（MiniArch vs Arch，未按当前源码复核）

| 方面 | MiniArch | Arch |
|---|---|---|---|
| Query 缓存粒度 | 预计算 `Archetype[]` + `ChunkView[]` 快照 | `Archetype[]` 列表 |
| 失效机制 | archetype 数量 + per-archetype segment 数（两段式） | Archetypes 集合 hash code | archetype 数量比较 |
| 组件拷贝 | 仅重叠组件 | 全量拷贝 |
| Set 快路径 | 已有组件时 in-place set | 总是迁移 |

> 注：上表"失效机制"行的"重建策略"维度见 `kb-query-invalidation.md`——MiniArch 是**增量 append**（只扫新增 archetype），不是全量重建。

#### 旧场景的机制概括

- 512-bit bitmask 匹配 vs hash-based full rescan（Arch 每次重新计算 all）
- 实体迁移只拷贝重叠组件（遍历 destination signature 逐个匹配）
- Set 快路径避免不必要的 archetype migration
- 所有操作不产生临时对象
- Archetype 扁平化消除了 multi-chunk 开销

#### 旧场景的结论

- MiniArch 优势在结构操作适中时最大（+34% vs Arch）
- 极端负载下差异被带宽压平，但内存确定性成立
- 对游戏服务器和帧率敏感场景 = 同性能 + 零 GC 暂停

## 决策

- S1–S13 用来观察各自负载下的当前实现，不以单轮近似值宣称全面领先或显著差异。
- S14 三库计算式与 100K 实体规模一致，但分区不同：MiniArch 的 `Query.ForEachChunkParallel` 自 2026-11-30 起总是按行粒度 `ceil(R/ProcessorCount)` 切分非空视图（此前是 chunk 少于 CPU 时才切实体子区间；上文 2026-10-10 数据测的是旧路由）；Friflo 使用 `ParallelJobRunner`；Arch harness 对预收集的 `Chunk[]` 做 `Parallel.For`。这是当前策略对比，不是相同调度器/分区的实验。
- S15 明确是 MiniArch 顺序版本对 Friflo/Arch 并行版本，单独列示；不能将该差距表述为同策略内核速度差距。
- S16-ParallelSkew（2026-11-30 新增）只有 MiniArch 行是倾斜负载（100K 行在一个原型 + 64 个匹配的空原型）；Friflo/Arch 行复用未倾斜的 S14，仅作参照，**不得做跨库比较**。它只用于 MiniArch 自身按行分区的前后对比（11-30 单轮约 4×，见 `kb-changelog.md` §2026-11-30；2026-12-06 两轮 MiniArch S16 为 33,429 与 16,221，未复现该量级，见上节）。
- 独立只读核对未见 S13 漏查询、S10 少新增/少销毁等明确跳工作证据；这不等于完整跨库结果等价证明。发现差距后先做专项或分段测量，再解释原因。

## 认知模型

- 计时循环累计的 checksum 随迭代次数变化，不能直接比较跨库相等性；它不是功能正确性 oracle。
- `GC Gen0/1/2` 是收集次数，不是分配字节数。尤其不能把 `0/0/0` 转写成“零分配”；新 `Allocated B` 列才是整个测量窗口的全进程分配差值。
- 场景名是负载标签；不同场景一轮的工作量不同，不能相加吞吐量生成“总分”，也不与 Hero 的 rounds/s 混比。单轮 FGS 数字不是稳定值：同一台机器上两轮之间单元格可差 20–50%，引用前两轮都要看。

## 入口

- 跨 Friflo / Arch 场景：`tools/perf/FrifloGameScenarios.Perf/Program.cs`、`ArchScenarios.cs`、对应 `.csproj`。
- 默认完整运行：`dotnet run -c Release --project tools/perf/FrifloGameScenarios.Perf`。
- 首个参数是场景名前缀；只跑一个场景宜传完整名称，例如 `-- S12-FollowTheLeader`。`S1` 会同时匹配 S10–S16，不是仅 S1。
- 其他工具与单位消歧：`kb-perf-harnesses.md`；历史 GameTickSim 数据：`kb-gameticksim-scenarios.md`。

## 坑点

### FrifloGameScenarios S10 MixedLoad 排查结论

> 以下数据来自 2026-06 历史排查，为 benchmark 伪影分析记录。当前代码可能产生不同数值，此处仅保留作为方法论参考，不反映当下性能状态。

- 旧版 S10 使用 `List<Entity>.RemoveAt(0)` 做 FIFO 删除，会把 benchmark 变成句柄数组搬迁压测，而不是 ECS 混合负载压测。
- 隔离实验结果：
  - `List+Random`：MiniArch 2491 ops/s，Friflo 1121 ops/s，复现约 2.2x 差距。
  - `ListNoRand`：MiniArch 2760 ops/s，Friflo 1170 ops/s，去掉随机读后差距仍在，随机读不是主因。
  - `Queue+Rand`：MiniArch 13517 ops/s，Friflo 13596 ops/s，改用 O(1) FIFO 后差距消失。
  - `QueueNoRand`：MiniArch 31589 ops/s，Friflo 30404 ops/s，真实 create/query/destroy 混合负载接近。
- 机制：`RemoveAt(0)` 每轮 200 次、列表约 15K 元素，约移动 300 万个 entity handle。MiniArch `Entity` 是两个 `int`（8B）；Friflo `Entity` 源码注明 16B（`EntityStore` 引用 + raw id/revision）。因此 Friflo 在这个 benchmark 里搬迁字节量约为 MiniArch 的 2 倍。
- 结论：S10 原始 2.2x 差距是 benchmark 容器选择造成的伪影；用于 ECS 对比时应使用 `Queue<T>` 或 ring buffer 表达 FIFO 生命周期，不应使用 `List.RemoveAt(0)`。
