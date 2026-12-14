---
title: Performance Harnesses Disambiguation
module: Meta
description: Matrix of every performance harness in miniArch — what each measures, current baselines, which one is the regression gate, and which deleted harness each surviving tool replaces
updated: 2026-12-13
---
# Performance Harnesses Disambiguation

## 这个模块是干什么的

- 这个页负责：
  - 结论：miniArch 有多套性能工具，用相似的词汇（rounds/s、ticks/s、ops/s）测完全不同的东西。"架构"里的矩阵列出仓库里**全部**现存的 perf / ValueLab 项目和 `MiniArch.Benchmarks` 的运行模式（2026-11-30 起每个都在 `miniArch.sln` 内并随它编译）。
  - **唯一作为架构回归门禁的是 `HeroComing.Perf`**；改回滚路径另跑 `RollbackState.Perf`（它带分配门），Watch API 发布/优化时另跑 `WatchApi.Perf`。
  - 2026-11-30 删除了 5 个过时 harness（`PhaseProfile`、`CommandBuffer.Perf`、`Throughput.Perf`、`QueryInvalidation.Perf`、`SetTrackingBenchmark`）和 HeroPipeline 的 `PipelineBenchmarkTests`；它们原来测的东西现在用什么测，见"决策"下的"已删除的 harness"。
- 这个页不负责：
  - 各 harness 的测量结果、baseline 细节与完整 workflow：见矩阵"KB 页"列指向的页面，本页只做路由。
  - CPU 采样与 trace：见 `kb-profiling-workflow.md`。

## 架构

### 消歧矩阵

| Harness | 项目路径 | 测量什么 | 单位 | 当前 baseline | 是门禁？ | KB 页 |
|---------|---------|---------|------|--------------|---------|-------|
| **HeroComing.Perf** | `tools/perf/HeroComing.Perf` | 30s 固定时长 movement+attack 全帧吞吐 | rounds/s | Movement 3808.9 / Attack 2388.7（2026-12-14 刷新，见 `kb-hero-pipeline-regression.md`） | ✅ **AGENTS.md §5 强制** | `kb-hero-pipeline-regression.md` |
| **LockstepFrame.Perf** | `tools/perf/LockstepFrame.Perf` | 本地单端 10 阶段、wire 字节与 8/16 帧回滚追帧；另有 `--checksums` 矩阵；不是实际网络计时 | µs、B/frame | 无固定 baseline | ❌ 双校验收敛检查 | `kb-lockstep-playbook.md` |
| **RollbackState.Perf** | `tools/perf/RollbackState.Perf` | `CaptureState` / `CaptureState+RestoreState` 每帧耗时（7 次取最小）与每帧分配；场景：steady 1k/100k、flat/chunked 原型峰值后回落、原型每帧空/非空切换、回滚 + placeholder Replay。另有 `--scale` 大世界活列变化与窗口保留（不跑分配门） | us/frame、B/frame | 2026-11-30 改后：steady 1k 1.1/2.2；steady 100k 88/176；flat 峰值 30/51；chunked 峰值 191/418（capture / capture+restore µs）。耗时仅看趋势 | ⚠️ 分配门：任一场景稳态分配 >0 则退出码 1；耗时不设门 | `kb-snapshot-persistence.md` |
| **WatchApi.Perf** | `tools/perf/WatchApi.Perf` | Watch API 专项：ChangeWatch（恒等/投影）与 TransitionWatch 秒级吞吐、steady-state allocation、发布验证 | ops/s | 见 `kb-change-tracking.md` WatchApi.Perf 段 | ❌ API 发布/优化验证 | `kb-change-tracking.md` |
| **MiniArch.Benchmarks world-access** | `tests/MiniArch.Benchmarks` | 57 项访问、视图、完整移动及数组对照 | ns/实体或次、B/pass | `120020c` | ❌ A/B | `kb-core-ecs.md` |
| **CommandStream.Profile** | `tools/perf/CommandStream.Profile` | 默认 7 场景专剖；`--matrix` 固定工作量 12 项，含 record/submit/snapshot/clear 分阶段；`--lifecycle` 14 项（含整组、乱序） | ticks/s 或 µs/帧 | `compare.py` 指定两版 | ❌ CPU sampling 与 A/B | `kb-command-stream.md` |
| **CommandBufferGame.Perf** | `tools/perf/CommandBufferGame.Perf` | 稳态游戏 tick：query → record → Submit/Playback 到复用 world，MiniArch CommandStream vs Friflo vs Arch；含 query/record/apply 阶段占比、GC、heap delta | ticks/s | 见 `kb-commandstream-game-perf.md` | ❌ 竞品对比 | `kb-commandstream-game-perf.md` |
| **GameTickSim.Perf** | `tools/perf/GameTickSim.Perf` | 场景化三方对比（MiniArch vs Arch vs DefaultEcs） | ticks/s | 见各场景 | ❌ 竞品对比 | `kb-gameticksim-scenarios.md` |
| **FrifloGameScenarios.Perf** | `tools/perf/FrifloGameScenarios.Perf` | 15 场景跨 ECS 对比（MiniArch vs Friflo 3.x vs Arch 2.x），含子弹地狱/MMO/RPG/AI 等；另有 `--leader-projection`（单库 S12 复用率）、S16-ParallelSkew（2026-11-30 新增，仅测 MiniArch 并行分区倾斜） | ticks/s | 见各场景 | ❌ 竞品对比 | `kb-ecs-comparison.md` |
| **S10Simd.Perf** | `tools/perf/S10Simd.Perf` | S10 MixedLoad（15K 实体，每帧 create/toggle/2 个 chunk 查询/destroy），`[Params]` 覆盖 1/4/8/16 个原型；5 个变体：MiniArch 与 Friflo 各有标量与 `Vector256` 手写 SIMD 写法，Arch 只有标量（BenchmarkDotNet） | BDN 时间/op | 无固定 baseline | ❌ 竞品对比 | `kb-ecs-comparison.md`（S10 排查段）；`docs/comparison.md` §4 引用它 |
| **DestroyMany.Perf** | `tools/perf/DestroyMany.Perf` | `Destroy(ReadOnlySpan<Entity>)` / `Destroy(query)` vs guarded `for Destroy`，稳态吞吐 + steady-state alloc + threshold sweep + correctness verify | speedup / us/op | 2026-07-10 稳态：full dense 1.9×；query 2.3×；sweep crossover ≈30%（cascade 场景随层级退役删除；`Clear(query)` 对照随 2026-11-30 API 删除移除）。现行验收：Query 两场景 ≥1.20×；full 与 R/M ≥50% 冷 span 共用 ≥0.65× 底线（见 `kb-safety-proof.md`） | ❌ API 专项证明 | `kb-core-ecs.md` |
| **ComponentBucketIndex.Perf** | `tools/perf/ComponentBucketIndex.Perf` | ComponentBucketQuery 与直接 scan / 手动全量建桶的 Count、Read、Write、freshness 对比 | rounds/s、B/round | 见 `kb-component-bucket-index-mvp-report.md` | ❌ API 专项证明 | `kb-component-bucket-index-mvp-report.md` |
| **QueryPlan.ValueLab** | `tools/perf/QueryPlan.ValueLab` | 同语义投影、批量聚合、Top-K、逻辑 key 关联的手写候选策略；含每操作索引重建与输出，不含语言编译 | us/op、B/op | 见价值报告，非固定回归 baseline | ❌ 语言价值验证（未实现语言） | `kb-query-language-value.md` |
| **FrameReadModels.ValueLab** | `tools/perf/FrameReadModels.ValueLab` | `FrameLookup` 与被否决的消费形态（DirectForEach、chunk-run、LinkedRow 等）的正确性矩阵与性能 | us/op | No-Go 证据，非回归 baseline | ❌ 决策证据；`--correctness-only` 只跑正确性 | `kb-frame-read-models.md` |
| **ManagedEntityMap.ValueLab** | `tools/perf/ManagedEntityMap.ValueLab` | Entity → managed object sidecar 与 dictionary / dense user 写法对比 | us/op | No-Go 证据，非回归 baseline | ❌ 决策证据；`--correctness-only` 只跑正确性 | `kb-managed-entity-sidecar-evaluation.md` |
| **SubmitAndSnapshotAsync 内联测量**（历史；API 2026-11-30 删除） | `kb-cache-optimization.md` "SubmitAndSnapshotAsync 双缓冲池化" | CommandStream async submit+snapshot 稳态吞吐 | rounds/s | Movement-Stream 1818 / Attack-Stream 1101（2026-06-22 历史 datapoint，路径已不存在、不可复现） | ❌ 优化验证 | `kb-cache-optimization.md` |

#### `tests/MiniArch.Benchmarks` 的运行模式

`Program.cs` 按第一个参数分派，其余参数交给对应 runner；没有匹配的模式时交给 BenchmarkDotNet switcher。

| 模式 | 测量什么 | 单位 | KB 页 |
|---|---|---|---|
| （无模式，BenchmarkDotNet） | `QueryBenchmarks`、`ParallelQueryBenchmarks`、`SnapshotBenchmarks`、`StructuralChangeBenchmarks`、`CommandBufferBenchmarks` 微基准，多数附 Arch 对照（`tools/scripts/benchmark.ps1` 默认注入 `--filter *`）。`QueryBenchmarks` 仍直接驱动 internal `QueryCache.GetArchetypeSpan`，改成公共路径会改变测得的数字，需单独测量后再改 | BDN 时间/op、分配 | `kb-test-workflow.md` |
| `throughput` | `ThroughputRunner`：同 workload 固定时长 MiniArch vs Arch（如 `query-with-all-entity`、`query-with-all-component-span`） | ops/s | `kb-throughput-workflow.md` |
| `throughput-cb` | `CommandBufferThroughputRunner`：CommandBuffer 场景固定时长吞吐（`tools/scripts/throughput.ps1 -Mode command-buffer`）；引擎为 "Mini Submit"、"Mini Sync+Snp"（`Snapshot` + `Submit`）与 "Arch CommandBuffer"；2026-11-30 起无 async 引擎（"Mini Async+Snp" 随 API 删除） | ops/s | `kb-throughput-workflow.md` |
| `profile-query` | `QueryProfilingRunner`：固定 query workload（entity / component-row-wise / component-span，hot / cold），供 `dotnet-trace` 附加 | 采样宿主 | `kb-profiling-workflow.md` |
| `command-buffer` | 无参数时是 128 实体的 existing-heavy smoke（耗时 + 分配）；`--full` 跑 `CommandBufferBenchmarks` | ms、B / BDN | `kb-test-workflow.md` |

### 为什么数字差这么多？

- **HeroComing.Perf 3808.9 rounds/s**（Movement；2026-12-14 基线）≈ 每秒 3808.9 个完整游戏帧（500 players + 500 enemies on 100×100 grid，含 query + command + submit 全链路）
- **SubmitAndSnapshotAsync 1818 rounds/s**（历史）≈ 每秒 1818 个全帧（同 HeroComing 场景但走 async submit+snapshot 路径；2026-06-22 历史 datapoint，该 API 已于 2026-11-30 删除，数字不可复现，仅供追溯）
- **GameTickSim ticks/s** ≈ 各场景自定义（Combat 3274、ParticleStorm 1691 等），每个场景测量不同的 workload 组合
- **FrifloGameScenarios.Perf ticks/s** ≈ 15 个跨库对比场景（S1-S15），详见 `kb-ecs-comparison.md`
- **S16-ParallelSkew ticks/s** ≈ S14 的 100K 行全部落在一个原型，外加 64 个匹配但为空的原型（匹配视图数多于核数）。**只有 MiniArch 行是倾斜负载**；Friflo/Arch 行复用未倾斜的 S14 workload，仅作参照，不可做跨库比较。用于验证 `ForEachChunkParallel` 按行分区（见 `kb-parallel-query.md`）：2026-11-30 改为按行分区后约 4×（基线 ~7.3k ticks/s），S14 在噪声内不变
- **CommandBufferGame.Perf ticks/s** ≈ 一次完整稳态 tick（query + record + apply），三方同构；phase 占比比总 ticks/s 更能定位瓶颈
- **CommandStream.Profile ticks/s** ≈ 同一 workload 内的 ticks/s 可比对；不同 workload 的数字差异由 record 密度/结构变更频率决定
- **WatchApi.Perf ops/s** ≈ 每秒执行 Watch scenario operation 的次数（如一次 `Diff`，或 churn 场景中的 mutation + `Diff` + `Snapshot`），用于同一 scenario 内 before/after 比较，不与 Hero rounds/s 比较
- **ComponentBucketIndex.Perf rounds/s** ≈ 固定 entity/key 分布下各策略完成一次 Count/Read/Write/freshness workload 的轮数，只在同一 workload/partition 的列间或 before/after 比较
- **DestroyMany.Perf speedup** ≈ 同一 world shape 下 guarded `for Destroy` 总耗时 / batch API 总耗时；setup 不计时，适合证明 Destroy batch API 本身，不可和 Hero rounds/s 比。
- **MiniArch.Benchmarks throughput ops/s** ≈ 每秒完成的 workload 迭代数（一次迭代 = 一次完整 query 遍历等），只在同一 workload 的 MiniArch/Arch 两列间或 before/after 比较

## 决策

- 门禁只有一个：`HeroComing.Perf` 跑完整游戏帧（query + command + submit），AGENTS.md §5 规定架构变更必须过它；其余 harness 各自证明一个 API 或回答一个跨库问题，不设吞吐阈值。`RollbackState.Perf` 例外地带分配门，但耗时同样不设门。
- 名字和实际测量不符、或与现存工具重复的 harness 直接删除，不保留"以后可能用"的副本（AGENTS.md 激进 YAGNI）。
- `tools/perf/` 下的项目不持有 `InternalsVisibleTo`（2026-11-30 收回，`HeroComing.Perf` 与 `GameTickSim.Perf` 本来就只用公开 API）；需要驱动 internal 的基准放在持有 IVT 的 `MiniArch.Benchmarks`。

### 已删除的 harness（2026-11-30）

删除提交 `135975b`（tools/perf 与 SetTrackingBenchmark）、`ff822dc`（PipelineBenchmarkTests）。删除理由都是"测的不是它名字说的东西，或与现存工具重复"；它们产出的旧数字只在 git 历史里有效，不要再引用为当前结果。

| 已删除 | 当时测什么 / 为什么删 | 现在用什么测 |
|---|---|---|
| `tools/perf/PhaseProfile` | CommandStream record vs submit 分段计时（DenseExisting 10k）；预热会对已改过的实体重放 strict Set/Add，第 2 次迭代 Submit 就抛；同一 CommandStream 以 CB/CS 两个别名测两遍。README/`docs/comparison.md` 里的 Set-heavy +27-65%、12-48% 等数字出自它，已一并删除 | 分阶段：`CommandStream.Profile`；跨库稳态：`CommandBufferGame.Perf` |
| `tools/perf/CommandBuffer.Perf` | CommandStream microbenchmark；同一实现以 "CB"/"CS" 打印两次 | `CommandStream.Profile`、`MiniArch.Benchmarks -- command-buffer --full`、`CommandBufferGame.Perf` |
| `tools/perf/Throughput.Perf` | 自包含临时吞吐控制台；宽写入行是已删 EachSpan 标签下的重复，读取行与 `ThroughputRunner` 重复 | `MiniArch.Benchmarks -- throughput`（`kb-throughput-workflow.md`） |
| `tools/perf/QueryInvalidation.Perf` | 名为 query 失效，但 churn 只在已有原型内，从不触发失效；也是唯一需要 IVT 的 perf 项目 | query 迭代与刷新：`MiniArch.Benchmarks -- profile-query`（hot = 稳态遍历，cold = refresh/匹配）与 `throughput`；真实负载：Hero 门禁、`GameTickSim.Perf` |
| `tests/MiniArch.Benchmarks/SetTrackingBenchmark.cs` | 旧 push 式 tracking 对 `Set` 的开销；pull 式 Watch 模型已没有这项开销 | `WatchApi.Perf`（Set + Diff） |
| `tests/HeroPipeline.Tests/PipelineBenchmarkTests.cs` | 无断言的 per-operation cycles/s 微基准（2026-05-29 Movement 48,883 cycles/s 等），不是门禁 | 无专用替代；CPU 采样见 `kb-profiling-workflow.md`，门禁见 `kb-hero-pipeline-regression.md` |

同一轮还删除了 `src/MiniArch` 对 `HeroComing.Perf`、`GameTickSim.Perf`、`Throughput.Perf`、`QueryInvalidation.Perf` 的 `InternalsVisibleTo`（`135975b`）、SharedInfrastructure 对 `Throughput.Perf`（`135975b`）与 `MiniArch.Tests`（`0acc31e`）的授权，以及 `ThroughputRunner` 的 EachSpan workload（`5253b5f`）。现在 `src/MiniArch` 只对 `MiniArch.Tests`、`MiniArch.Benchmarks`、`MiniArch.SharedInfrastructure`、`HeroPipeline.Tests`、`MiniArch.Soak`、`MiniArch.LockstepSoak` 开放 internal；`tools/perf/` 下没有项目持有 IVT。

## 认知模型

- 把每个 harness 看成一把只能和自己比的尺子：不要跨 harness 比较数字，同 harness、同 workload 内的 before/after 对比才有意义（各单位的含义见"为什么数字差这么多？"）。
- 单位名相同不代表口径相同：Hero 的 round 是一个完整游戏帧，throughput 的 op 是一次 workload 迭代，WatchApi 的 op 是一次 scenario 操作，DestroyMany 输出的是加速比。

## 入口

### 如何选择

```
你的任务是什么？
├── 架构变更后验证没退化 → HeroComing.Perf --check-baseline（唯一门禁）
├── 多 host 整帧成本 / 回滚后追帧 → LockstepFrame.Perf（多端正确性另跑 LockstepSoak）
├── 改动 CaptureState/RestoreState 或回滚相关存储 → RollbackState.Perf（Hero 不覆盖回滚）
├── 验证 Watch API 吞吐/分配发布状态 → WatchApi.Perf
├── 聚焦 CommandStream 热点定位 → CommandStream.Profile + dotnet-trace
├── CommandStream 真实稳态 tick（含跨库） → CommandBufferGame.Perf
├── 对比 MiniArch vs Arch/DefaultEcs/Friflo → GameTickSim.Perf，或 FrifloGameScenarios.Perf 的 15 场景（SIMD 写法看 S10Simd.Perf）
├── 同 workload MiniArch vs Arch 固定时长吞吐 → MiniArch.Benchmarks -- throughput
├── query 迭代 / 刷新热点（chunked 枚举、ChunkView 访问、EnsureRefreshed） → MiniArch.Benchmarks -- profile-query（hot/cold）+ throughput 的 entity / component-span workload
├── 证明 Destroy(ReadOnlySpan<Entity>)/Destroy(query) 快于 guarded for Destroy → DestroyMany.Perf
├── 验证 ComponentBucketQuery 的 scan/建桶性能定位 → ComponentBucketIndex.Perf
├── 判断声明式查询层是否有策略选择价值 → QueryPlan.ValueLab（不是语言性能测试）
├── 复核 FrameLookup / managed sidecar 的 No-Go 结论 → 对应 ValueLab
├── 微观 per-operation 分析 → 没有专用 harness；用 kb-profiling-workflow.md 的 CPU 采样，或在 MiniArch.Benchmarks 里写 BenchmarkDotNet case
└── CPU 采样找其他热点 → 见 kb-profiling-workflow.md（不是 harness，是工具）
```

### 运行方式

```bash
# 门禁（必须 -c Release）
dotnet run -c Release --project tools/perf/HeroComing.Perf --check-baseline

# 人工刷新 baseline（不要用于普通门禁）
dotnet run -c Release --project tools/perf/HeroComing.Perf --update-baseline

# CaptureState/RestoreState 回滚耗时 + 稳态分配门（任一场景分配 >0 则退出码 1）
dotnet run -c Release --project tools/perf/RollbackState.Perf

# 大世界、跨实体关联读取、单端帧分解（加 --smoke 可缩短后两项）
dotnet run -c Release --project tools/perf/RollbackState.Perf -- --scale --sizes 100000,500000 --window 8
dotnet run -c Release --project tools/perf/FrifloGameScenarios.Perf -- --leader-projection
dotnet run -c Release --project tools/perf/LockstepFrame.Perf -- --hosts 2,4,8 --rollback 8,16

# Watch API 专项吞吐/分配验证（秒级 warmup + measure）
dotnet run -c Release --project tools/perf/WatchApi.Perf -- --entity-count 10000 --warmup-seconds 2 --duration-seconds 5

# CommandStream 热点定位（配合 dotnet-trace）
dotnet run -c Release --project tools/perf/CommandStream.Profile -- --scenario create-small4

# CommandStream 稳态游戏 tick（MiniArch vs Friflo vs Arch）
dotnet run -c Release --project tools/perf/CommandBufferGame.Perf

# 竞品对比
dotnet run -c Release --project tools/perf/GameTickSim.Perf
dotnet run -c Release --project tools/perf/FrifloGameScenarios.Perf
dotnet run -c Release --project tools/perf/S10Simd.Perf

# MiniArch.Benchmarks 模式
dotnet run -c Release --project tests/MiniArch.Benchmarks -- throughput --workload query-with-all-entity --engine both
dotnet run -c Release --project tests/MiniArch.Benchmarks -- profile-query --scenario with-all --temperature hot --entity-count 100000 --duration 8 --warmup 1
dotnet run -c Release --project tests/MiniArch.Benchmarks -- command-buffer --full

# Destroy(ReadOnlySpan<Entity>) / Destroy(query) API 专项证明（内置 correctness verify）
dotnet run -c Release --project tools/perf/DestroyMany.Perf

# ComponentBucketQuery 专项矩阵
dotnet run -c Release --project tools/perf/ComponentBucketIndex.Perf

# 声明式查询层价值验证（手写候选策略，不是语言实现）
dotnet run -c Release --project tools/perf/QueryPlan.ValueLab

# ValueLab 正确性矩阵
dotnet run -c Release --project tools/perf/FrameReadModels.ValueLab -- --correctness-only
dotnet run -c Release --project tools/perf/ManagedEntityMap.ValueLab -- --correctness-only

# 详细 workflow 见各 KB 页
```

### CommandStream 跨版本 A/B（2026-12-13）

`dotnet run -c Release --project tools/perf/CommandStream.Profile -- --matrix` 输出固定工作量 CSV，末尾可再加一个场景名（如 `mixed`）。正式比较每个场景用独立进程，避免前序场景的 PGO 影响。**不要两边分别构建 harness**：旧提交没有矩阵入口，使用新版同一份程序，只替换运行时。以下从新版仓库根执行，使用新的输出目录：

```bash
set -e
d=artifacts/command-ab
mkdir -p artifacts && mkdir "$d"
dotnet build tools/perf/CommandStream.Profile -c Release
cp -r tools/perf/CommandStream.Profile/bin/Release/net8.0 "$d/new"
cp -r "$d/new" "$d/old"
git worktree add --detach ../miniarch-cs-base 444a4f2
dotnet build ../miniarch-cs-base/src/MiniArch -c Release
cp ../miniarch-cs-base/src/MiniArch/bin/Release/net8.0/MiniArch.dll "$d/old/"
git worktree remove ../miniarch-cs-base
python tools/perf/CommandStream.Profile/compare.py "$d/old" "$d/new" "$d/raw.csv" --pairs 8 --mask 0x5500
```

`--mask` 是本机的逻辑 CPU 掩码，其他机器按拓扑调整或不传。CSV 已存在会拒绝覆盖。脚本校验 harness 二进制相同，在 A 上先枚举场景（不计分），随后 AB/BA 轮换，要求每次帧数、存活数、双 checksum、发包末帧 SHA256 一致。组件 AQN 参与 checksum，跨程序集版本对拍要注意版本号。每次 12 块预热、11 块测量，取墙钟中位块的各阶段；分配和 Gen0 统计覆盖全部测量块。每项增益 = A 进程中位耗时 / B 进程中位耗时 − 1，总分先对比值等权取几何平均再减 1。工作负载、敏感性及交叉验证见 `kb-command-stream.md`。

### World 生命周期 A/B（2026-12-13）

按上例准备两个目录，但基线改用 `12fb2c1`。用同一新版 harness 执行以下两条；单项可直接运行 `dotnet run -c Release --project tools/perf/CommandStream.Profile -- --lifecycle move`。

```bash
python tools/perf/CommandStream.Profile/compare.py "$d/old" "$d/new" "$d/world.csv" --pairs 6 --mask 0x5500 --lifecycle
python tools/perf/CommandStream.Profile/compare.py "$d/old" "$d/new" "$d/stream.csv" --pairs 6 --mask 0x5500
```

`--lifecycle` 不汇总极端取消和常规路径。直写时 `record/submit` 为创建/销毁，直接迁移只用第一列；末阶段改为 `replay`。先跑一帧建稳态；四种取消场景另在独立的 256 实体 World 先跑 8192 帧 `Prime`，降低快版本测量块过短、未完成分层编译的风险。详见 `kb-core-ecs.md`。

### 双 checksum 与快照 A/B（2026-12-13）

单跑：`dotnet run -c Release --project tools/perf/LockstepFrame.Perf -- --checksums`。这是**独立模式**，不是完整锁步帧。按上方 CommandStream A/B 例子建两份同一 Release 目录，项目换 `LockstepFrame.Perf`，基线换 `22328ec`，仅替换旧侧 `MiniArch.dll`。以下从仓库根执行，`$d` 沿用该例，Windows 的掩码按机器调整：

```bash
python - "$d" <<'PY'
import csv, ctypes, io, subprocess, sys
from pathlib import Path
root = Path(sys.argv[1])
assert ctypes.windll.kernel32.SetProcessAffinityMask(ctypes.c_void_p(-1), ctypes.c_size_t(0x5500))
oracle = None
for i in range(6):
    for side in (['old', 'new'] if i % 2 == 0 else ['new', 'old']):
        exe = root / side / 'LockstepFrame.Perf.dll'
        text = subprocess.check_output(['dotnet', exe, '--checksums'], text=True)
        rows = list(csv.DictReader(io.StringIO(text)))
        signature = [(r['case'], r['slots'], r['live'], r['operation'], r['digest']) for r in rows]
        if oracle is None: oracle = signature
        assert len(rows) == 35 and signature == oracle
        (root / f'{side}-{i}.csv').write_text(text, encoding='utf-8', newline='')
PY
```

- 同一进程固定顺序跑 7 个世界，每个世界 5 项。先用独立世界覆盖有序、乱序、小世界与字段慢路径，避免快版只跑到 Tier 0。正式每项预热 5 块，量 9 块，取块耗时中位数；每块次数看 `ChecksumMatrix.cs`。建世界、校验、首次分配流容量不计时，Save 与 Checkpoint 都写复用的 MemoryStream；`SHA256-v5` 只哈希预制的不含 CRC 的 v5 payload。每个测项分别取两侧进程中位数，再用旧耗时除以新耗时，见 `kb-snapshot-persistence.md`。
- 同样的两个目录不传 `--checksums` 则跑默认完整锁步帧。正式报告另跑 4 对，按规模对每进程总帧 p50、p99、Verify 等分别取中位数，见 `kb-lockstep-playbook.md`。

### World 访问 A/B（2026-12-13）

单跑 `dotnet run -c Release --project tests/MiniArch.Benchmarks -- world-access`。跨版按上面 CommandStream 配方准备独立目录：基线 `120020c`，构建项目和复制目录改为 `tests/MiniArch.Benchmarks`，两侧共用同一新版 harness，只替换 old 的 `MiniArch.dll`。以下代替最后的 `compare.py` 调用：

```bash
for i in 0 1 2 3 4 5; do
  order='old new'; if ((i % 2)); then order='new old'; fi
  for v in $order; do
    dotnet "$d/$v/MiniArch.Benchmarks.dll" world-access >"$d/$v/$i.csv"
  done
done
```

- 正式测量父进程绑核 `0x5500`（按机器调整）。每进程先 prime 三轮，再测 7 个世界，各项热身 5 块、计时 9 块取中位数。仅 `views` 为 ns/次，其余 ns/实体；`B/pass` 为当前线程每轮分配。逐文件比较 57 行的 case、operation、entities、chunks、result 一致及分配为零；程序内核对求和及最终每个实体位置。
- 各侧对 6 个独立进程取中位数，吞吐比 = old/new。仅 `get/ref/try/ref-two/access-two/set` × hot/flat/mixed/chunked 取等权几何平均。`ordered-get` 是创建序，不保证物理序；`array-id` 与 `version-row` 是简化参照。`move` 包含每次获取 views 和每块取两列，`array-move` 走相同 Span 循环，不等于手写数组极限。
- 生命周期与命令流对照仍用上方 `CommandStream.Profile` 配方，基线同为 `120020c`，分别 `--lifecycle --pairs 6` 和 `--pairs 4`。`move-stream-shuffle` 的 Add 和 Remove 使用不同排列；两者若都用同一洗牌，下帧恰好又是物理序。

## 坑点

- 所有性能测量必须 `-c Release`（AGENTS.md 铁律），跑前清场（见 `kb-hero-pipeline-regression.md` 运行前提）
- `ThroughputRunner` 2026-11-30 删除的各 case `WarmUp` 方法从未被调用（`5253b5f`），预热前后都是 `--warmup N` 次 `RunIteration`；不要把这次删除当成测量方式变化
- wave 2（2026-11-30）改动的存储/Query 热路径（按 chunk 的实体枚举、`ChunkView` 访问、零拷贝晋升、`ArrayGrowth`）的 A/B 见 `kb-changelog.md` 的“wave 2/3 的 perf A/B”条目（Hero、FrifloGameScenarios S1/S3/S5/S11/S13、CommandBufferGame、DestroyMany、RollbackState 两轮交替）
- **机器忙时的微基准 A/B（2026-12-05）**：后台进程抢 CPU 时，不固定核的中位数会偏高约 30%，A/B 结论不可用。做法：每个变体单独构建一份二进制（不要在两次运行之间重编译同一份），交错运行、每轮轮换顺序、每个场景一个进程，用 `cmd /c start /B /WAIT /AFFINITY 5500 /ABOVENORMAL <exe>` 固定到 4 个物理核；报告 最小/次小/中位数，低端可比。A/A（同一提交构建两份）差异约 1.5–3%，个别列单轮到 6%；同一进程里不受改动影响的段（seglab 的 record 列）当噪声对照，看多个场景同一列是否同向再下结论。实测例子见 `kb-command-stream.md` “2026-12-05 可读性清理”。
