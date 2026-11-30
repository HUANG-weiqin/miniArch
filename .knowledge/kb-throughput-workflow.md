---
title: Throughput Workflow
module: Workspace
description: Reusable fixed-duration throughput comparison workflow for MiniArch and Arch workloads
updated: 2026-11-30
---
# Throughput Workflow

## 这个模块是干什么的

- 记录仓库内可复用的吞吐量对比流程
- 给 `MiniArch` 和 `Arch` 在相同 workload 下输出固定时长 `ops/s` 对比

## 架构

- 核心组成：
  - `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/ThroughputRunner.cs`
  - `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/BenchmarkWorldFactory.cs`
  - `tools/scripts/throughput.ps1`
- 数据流 / 控制流：
  - `dotnet run -c Release --project tests/MiniArch.Benchmarks -- throughput ...`（或 `tools/scripts/throughput.ps1`）→ 根据 `workload + engine + entityCount` 构造固定 case → `WarmupAndMeasure<T>`（泛型约束，消除 interface dispatch；`--warmup N` 次 `RunIteration` 预热，case 自身不再有 `WarmUp` 方法）→ 固定时长循环 → 每轮累计 iteration count 和 checksum → 输出 avg/median/best ops/s

## 决策

- 当 benchmark short job 方差偏大时，优先补 fixed-duration throughput 对比
- throughput runner 只输出 `ops/s` 和相对差距，不承担采样定位职责
- Execute 方法必须加 `[MethodImpl(NoOptimization)]` + checksum 依赖实际结果，防止 .NET 8 PGO 死存储消除
- workload 名只有一张表：`ThroughputRunner.FormatWorkload`，参数解析与 usage 文本都枚举 `Enum.GetValues<ThroughputWorkload>()` 经它取名（2026-11-30）。`query-with-all-eachspan` / `query-with-all-eachspan-wide` 已删除（MiniArch 早已没有 EachSpan，残留的 Arch-only case 让默认 `both` 引擎崩溃），保留 `ComponentSpan` 与 `Wide ComponentSpan` 等变体；传入旧名会打印 "Unsupported workload" 与 usage

## 认知模型

- 一套"同 workload、同预热、同持续时间"的吞吐对比框架

## 入口

- `tools/scripts/throughput.ps1`：直接可跑的吞吐入口
- `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/ThroughputRunner.cs`：runner 组织 repeat / warmup / compare
- `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/BenchmarkWorldFactory.cs`：复用已有 world shape
- `tests/MiniArch.Benchmarks/Program.cs`：`throughput`（本页）、`throughput-cb`（CommandBuffer 吞吐）、`profile-query`、`command-buffer` 分派
- 已删除（2026-11-30）：`tools/perf/Throughput.Perf`（自包含临时控制台，临时 benchmark 改写进 MiniArch.Benchmarks 或 scratch probe）与 `tests/MiniArch.Tests/Core/ThroughputRunnerTests.cs`（MiniArch.Tests 只依赖 `src/MiniArch`，runner 不再有单元测试；改 runner 后手动跑一次 `throughput` 核对输出）

## 坑点

- MiniArch 和 Arch 必须用同一个 world shape
- warmup 不一致会把 JIT/首次 materialize 混入 steady-state 吞吐
- checksum 不依赖 Set 结果时，.NET 8 PGO 会把 Set 调用当死存储消除
- `ops/s` 变快不代表分配也更好，仍需结合 MemoryDiagnoser
- Arch 的 `chunk.GetSpan<T>()` 返回 capacity 长度（含 unused default slots），会影响绝对吞吐和 checksum 解释
- 新 workload 必须同时给 MiniArch 和 Arch 实现
- 2026-11-30 删除 `IThroughputCase.WarmUp` 后，预热只剩 `WarmupAndMeasure` 的 `RunIteration` 循环；之前的数字若依赖 case 自己的 warm-up，与之后的数字不一定可比，引用新数字前先在同一版本上重跑
