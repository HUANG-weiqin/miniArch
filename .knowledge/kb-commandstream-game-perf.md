---
title: CommandStream Game Steady-State Perf
module: CommandBufferGame.Perf
description: Independent MiniArch CommandStream vs Friflo command-buffer + reused-world steady game benchmark (three scenarios)
updated: 2026-12-13
---
# CommandStream Game Steady-State Perf

## 这个模块是干什么的

- 这个模块负责：
  - 用独立 perf 项目对比 MiniArch CommandStream 与 Friflo 的 command buffer + World/Store 全链路，三个场景：SteadyCombat、ParticleStorm、HeroLight。`Main` 只跑这两方；`ArchSteadyCombatWorld` / `ArchParticleStormWorld` 类还在文件里，但没有接进 `Main`。
  - 模拟长期稳定游戏 tick：query 读取、record 命令、submit/playback 应用到复用 world。
  - 输出吞吐、checksum、live count、GC、heap delta，以及 query/record/apply 阶段占比。
- 这个模块不负责：
  - 微基准：旧的 `tools/perf/CommandBuffer.Perf` microbenchmark 已于 2026-11-30 删除；CommandStream 分阶段热点用 `tools/perf/CommandStream.Profile`，BenchmarkDotNet 微基准用 `tests/MiniArch.Benchmarks -- command-buffer --full`（见 `kb-perf-harnesses.md`）。
  - 证明 ECS 行为正确；行为正确性仍由单元测试覆盖。

## 架构

- 核心组成：
  - `tools/perf/CommandBufferGame.Perf/Program.cs`：组件、runner、三方场景实现都在单文件中，保持独立。
  - `MiniArchCommandStreamSteadyCombatWorld`：`MiniArch.World` + `MiniArch.Core.CommandStream.Submit()`。
  - `FrifloSteadyCombatWorld`：`EntityStore` + `GetCommandBuffer()` + `ReuseBuffer = true` + `Playback()`。
  - `ArchSteadyCombatWorld`：`Arch.Core.World` + `Arch.Buffer.CommandBuffer.Playback(world, true)`。
- 数据流 / 控制流：
  - setup 一次创建 actor/projectile 稳态世界。
  - 每 tick 先 query actor/projectile，收集待销毁 projectile。
  - record 阶段 set actor 热组件、toggle status、destroy projectile、spawn projectile。
  - playback/submit 后活体数量保持稳定。

## 决策

- 新建独立项目，而不是扩展当时的 `tools/perf/CommandBuffer.Perf`（历史；该项目已于 2026-11-30 删除）：旧项目偏 microbenchmark，且包含 world 重建等不适合真实稳态对比的因素。
- 2026-11-30 起本项目在 `miniArch.sln` 内（每个被跟踪的 csproj 都在，`tools/scripts/build.ps1` 强制）；它曾经的契约测试 `CommandBufferGamePerfTests` 随 MiniArch.Tests 只依赖 `src/MiniArch` 而删除。
- Friflo/Arch 使用 NuGet 包版本，保证结果可复现；源码路径只用于核对 API 行为。
- 不使用 `List.RemoveAt(0)` 等 benchmark 容器伪影；销毁目标来自 projectile query scratch buffer。
- Arch 的 CommandBuffer 创建返回 buffered entity，不能直接作为后续真实 handle 保存；因此新 projectile 通过后续 query 参与生命周期，而不是外部队列追踪。
- 2026-06-26：移除 `MiniArchSteadyCombatWorld`（CommandBuffer 版）。它与 `MiniArchCommandStreamSteadyCombatWorld` 已是同一实现（CommandBuffer 类被删，alias 一并移除），重复场景只产生相同数字。MiniArch 场景现统一走 CommandStream。

## 认知模型

- 理解这个模块时，应该把它看成：
  - 一个"真实帧管线"压测：读世界 → 录制结构变化 → 批量应用 → 下一帧继续。
- 这个模块里最重要的抽象是：
  - 稳态世界：不在测量循环内重建 world/store。
  - 同构 tick：三方吃相同规模、相同阶段、相同命令数量。
- 常见误解：
  - checksum 三方必须完全相等。不同 ECS 的 entity id 分配和 chunk 顺序可能不同，checksum 主要用于防止 JIT 消除和粗略 sanity check。
  - 只看总 ticks/s 就足够。phase 占比可以判断瓶颈在 query、record 还是 playback/apply。

## 入口

- 第一次读或加功能，先看：
  - `tools/perf/CommandBufferGame.Perf/Program.cs`：完整场景实现和输出格式。
  - `docs/internal/plans/2026-06-09-commandbuffer-game-steady-design.md`：设计背景与公平性规则。
  - `docs/internal/plans/2026-06-09-commandbuffer-game-steady-plan.md`：实现步骤。
- 修 bug，先看：
  - `MiniArchCommandStreamSteadyCombatWorld.RecordCommands`、`FrifloSteadyCombatWorld.RecordCommands`、`ArchSteadyCombatWorld.RecordCommands`：各方命令数量是否仍对齐。
  - `QueryWorld`：销毁 scratch 收集逻辑是否引入容器伪影或漏算 live count。

## 坑点

- 历史上容易出问题的地方：
  - Arch CommandBuffer 的 `Create()` 返回 buffered entity，playback 后外部变量不会变成真实 entity handle。
  - Friflo CommandBuffer 要复用必须设置 `ReuseBuffer = true`，否则 playback 后继续记录会抛异常。
- 容易误判的地方：
  - Debug 运行的结果无意义，必须使用 `-c Release`。
  - heap delta 受包内部缓存和运行时行为影响，要结合 GC counts 与长时间趋势看。
  - HeroLight 的 MiniArch 分配（13–15 次 gen0/10 s，heap Δ 在 12～44 MB 之间跳，2026-12-06 五轮）来自测试代码每 tick 现场 `new QueryDescription().With<T>()`：每次 `With` 分配一个 `Type[]`。不是 CommandStream 分配；SteadyCombat / ParticleStorm 两方都是 0 GC。
- 改这里时要特别小心：
  - 改 spawn/destroy 数量时，三方都必须同步改。
  - 改 query 条件时，确保 actor query 不误扫 projectile，projectile query 不误扫 actor。

## 最新读数（2026-12-13）

`4e19021`，Ryzen 7 5700X3D 8C/16T，Windows，.NET SDK 8.0.428 / 运行时 8.0.34，Friflo.Engine.ECS 3.6.0。`dotnet run -c Release --project tools/perf/CommandBufferGame.Perf -- --warmup 3 --measure 10`，3 个独立进程，场景内 MiniArch → Friflo，未绑核。各侧 ticks/s 中位数（最小–最大），末列为中位数之比减一。本机日志 `artifacts/cross-4e19021/cbg-{1..3}.log`。

| 场景 | MiniArch | Friflo | 吞吐差 |
|---|---:|---:|---:|
| SteadyCombat | 6,591（6,455–6,675） | 3,871（3,807–3,907） | +70.3% |
| ParticleStorm | 4,202（4,196–4,211） | 1,775（1,664–1,821） | +136.8% |
| HeroLight | 699,799（699,636–700,382） | 360,762（346,874–364,248） | +94.0% |

- 三个场景各轮 live 一致，双方分别为 28,000 / 8,100 / 1,000。前两个场景双方三轮 GC 均 0/0/0；HeroLight 每 10 s 的 Gen0 为 18 vs 114–120。不可把无 GC 直接等同于无分配。
- ParticleStorm 的 Apply 占比约 52% vs 79%，结合 tick 耗时折算约 125 vs 442 µs/tick。此处比较整条命令管线，不是 Submit 微基准；没有对旧版做同轮 A/B，不能用两次跨库比值推断某项改动的收益。

## 历史读数（2026-12-06）

- 结论：当时 main（`fd41789`）三个场景 5 轮都领先 Friflo：SteadyCombat 均值 +30%，ParticleStorm 均值约 2.05×，HeroLight 均值 +68%。两库 5 轮区间在三个场景都互不重叠。
- 环境：AMD Ryzen 7 5700X3D，.NET SDK 8.0.428 / 运行时 8.0.34，Release，`--warmup 3 --measure 10`，Friflo 3.6.0。每轮命令 `dotnet run -c Release --no-build --project tools/perf/CommandBufferGame.Perf -- --warmup 3 --measure 10`，同一进程内 MiniArch 与 Friflo 各跑一次。运行期间机器上有 Antigravity、Gemini、claude 等后台进程，未关闭；原始日志在本地 `artifacts/perf-20261206/cbg-{1..5}.log`（gitignored）。
- 单轮波动：MiniArch SteadyCombat 极差 19%，Friflo HeroLight 26%。所以只看均值与区间，不看单轮。

| 场景 | 新 main ticks/s（5 轮均值） | 5 轮区间 | Friflo（5 轮均值） | 新 vs Friflo |
|---|---|---|---|---|
| SteadyCombat（20K 角色 + 8K 弹幕） | 4,668 | 4,155–5,049 | 3,600 | +30% |
| ParticleStorm（4K/帧 创建销毁） | 3,385 | 3,121–3,487 | 1,650 | +105% |
| HeroLight（1K 角色，两次 Submit/帧） | 519,486 | 489,019–571,679 | 309,441 | +68% |

- 与 2026-12-02 那轮（`7eab8f5`，5,196 / 3,516 / 596,424 vs Friflo 3,929 / 1,798 / 362,205）相比，两方绝对值都下降约 4–15%；本轮没有做 A/B，不把这个变化归因于代码。
- 同场景的 GC：SteadyCombat / ParticleStorm 两方都是 0/0/0；HeroLight 的 MiniArch 为 13–15 次 gen0/10 s，Friflo 为 86–112 次 gen0/10 s。
