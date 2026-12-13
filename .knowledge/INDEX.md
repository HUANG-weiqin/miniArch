---
title: Knowledge Index
module: KnowledgeIndex
description: .knowledge 知识库导航、模块地图与必读入口
updated: 2026-12-13
---

# Knowledge Index

`.knowledge/` 是当前默认的模块知识库。这里按"先读什么、再读什么"的方式组织。

> 架构变更历史和知识库校准记录见 `kb-changelog.md`。

## 模块地图

| 模块 | 知识页 |
|---|---|
| **入门 / 导航** | `kb-design-rationale.md`（**新人必读**：为什么是这样而不是那样）、`kb-glossary.md`（术语表）、`kb-perf-harnesses.md`（perf harness 消歧；机器忙时的固定核交错 A/B）、`kb-lockstep-playbook.md`（帧同步端到端 spine）、`kb-code-review-findings.md`（**审阅前必读**：已修复 bug 索引 + 按模块分段的已排除非 bug 猜想） |
| Workspace（仓库导航/脚本/流程） | `kb-repo-overview.md`、`kb-profiling-workflow.md`、`kb-throughput-workflow.md` |
| MiniArch.Core（ECS 运行时） | `kb-core-ecs.md`（列偏移、数组对照、free-id、整组迁移与生命周期 A/B）、`kb-architecture-review.md`、`kb-chunk-storage.md`（一种 chunk 表示：flat 存储即 chunk 0，零拷贝晋升）、`kb-cache-optimization.md`、`kb-partition-prototype-report.md` |
| MiniArch.Core CommandStream | `kb-command-stream.md`（2026-12-13 重写：连续切片、单遍直接提交、Clone 索引与 12 场景 A/B；typed/wire 共用规则、录制期折叠、写出期预算、回滚时间线、接收路径分段测量与 `FrameDelta` 编解码 JIT 坑点；2026-12-05 可读性清理：`ReplayCore` 四种重构全部变慢的实测）、`kb-deferred-create-design.md` |
| MiniArch.Core Query | `kb-query-invalidation.md`（原型数 + World 段追加计数，热检查 O(1)）、`kb-parallel-query.md` |
| 声明式查询层价值验证（非语言实现） | `kb-query-language-value.md`（QueryPlan.ValueLab 正反例 + GodBrave 实际查询、既有规则 IR 与编译摊销；区分优化层价值与 SQL 文本必要性） |
| MiniArch.Core ChangeTracking | `kb-change-tracking.md`（World.Watch pull-event 模型：唯一值 watch `ChangeWatch<TComponent,TValue,THandler>` + TransitionWatch，Snapshot+Diff，共用 EntityVersionSet；为什么不是 push event） |
| MiniArch.Core Snapshot | `kb-snapshot-persistence.md`（按列双校验与 A/B、保行序 Checkpoint v1 / v5 canonical wire + V5FormatSentinelTests 字节哨兵、严格 Load、双 checksum（仅 `World.Checksum`/`CanonicalChecksum` 入口；AQN 含程序集版本，发版即改 checksum）、版本单源 free-list 与 Capture/Restore 时间线） |
| 已移除的内置层级 / 迁移 | `kb-hierarchy-runtime.md`（扁平实体、旧层级存档和 opcode 的明确拒绝边界） |
| MiniArch.Diagnostics（诊断工具） | `kb-ecs-diagnostics.md`（WorldDiff、WorldValidator、EntityDump、WorldDigest） |
| MiniArch（用户 API 分层） | `kb-component-bucket-index-mvp-report.md`（ComponentBucketQuery MVP 最终报告——确定性 per-key scan、调用者提供 span 模式、零 core 入侵、正确性模型与性能矩阵）、`kb-frame-read-models.md`（Frame Read Models ValueLab / **FrameLookup&lt;TKey&gt; 已发布**：compact CSR 最小形态可用；逐 row DirectForEach、chunk-run、LinkedRow、DenseInt、EntityArray 均 No-Go；hot bucket/entity-only 禁用区间）、`kb-managed-entity-sidecar-evaluation.md`（Entity -> managed object sidecar 价值验证 No-Go：打败 dictionary 但未优于 competent dense user，serialization 不进 v1） |
| MiniArch.Tests（测试组织） | `kb-test-workflow.md`（只引用 `src/MiniArch`；测试地图、sln 成员强制、`deadcode.ps1`、PublicApiSentinel 含构造函数；span 批量删除测试须 > 8 个 handle） |
| MiniArch.Benchmarks（对比数据 + throughput/profile-query/command-buffer/world-access 运行模式） | `kb-ecs-comparison.md`、`kb-perf-harnesses.md`、`kb-throughput-workflow.md` |
| HeroPipeline.Tests | `kb-hero-pipeline-regression.md`（只剩 HeroComing.Perf 用的 pipeline 代码 + `ActionOwnerTests`；`PipelineBenchmarkTests` 已于 2026-11-30 删除） |
| HeroComing.Perf（回归门禁） | `kb-hero-pipeline-regression.md` |
| **浸没测试（必读）** | **`kb-soak-test.md`**（**🚨 这个测试存在！所有 miniArch 改动后应运行** — 长周期随机操作正确性验证器，已发现 6 个 Submit/Replay 不一致 bug（B1-B6），另有 B7-B17 来自代码审阅 / 用户报告） |
| **多 host 同步浸没测试** | **`kb-lockstep-soak.md`**（🚨 N host placeholder lockstep 收敛验证 — 补齐单 host soak 无法覆盖的 placeholder 模式（`new CommandStream(world, deferredEntities: true)`）多 host 交错收敛性） |
| **正确性验证报告** | **`kb-safety-proof.md`**（版本化验证快照：当前测试/性能门禁、历史 soak 证据及明确的非保证边界） |
| **内存安全硬化** | **`kb-memory-safety-hardening.md`**（2026-07-12 抗 OOM/栈溢出/算术溢出防御——M1-M9 硬化测试证明，**数据库场景必读**） |
| **确定性证明（选型必读）** | **`kb-determinism-proof.md`**（10 维确定性审计；v5 字段级 canonical checksum 跨进程/注册顺序稳定；含应用层边界） |
| GameTickSim.Perf（场景基准） | `kb-gameticksim-scenarios.md` |
| FrifloGameScenarios.Perf（15 场景跨 ECS 对比 + `--leader-projection` 目标复用率 + S16-ParallelSkew 并行分区倾斜，仅 MiniArch） | `kb-ecs-comparison.md`、`kb-perf-harnesses.md` |
| CommandBufferGame.Perf（CommandStream 真实游戏稳态压测；项目名沿用历史 `CommandBuffer`） | `kb-commandstream-game-perf.md` |
| LockstepFrame.Perf（单端完整帧分段、多 host 与 8/16 帧回滚、`--checksums`） | `kb-perf-harnesses.md`、`kb-lockstep-playbook.md`、`kb-snapshot-persistence.md` |
| RollbackState.Perf（CaptureState/RestoreState 耗时 + 稳态分配门 + `--scale` 大世界） | `kb-snapshot-persistence.md`、`kb-perf-harnesses.md` |
| WatchApi.Perf（Watch API 专项吞吐/分配） | `kb-change-tracking.md`、`kb-perf-harnesses.md` |
| 其余 tools/perf（DestroyMany、S10Simd、ComponentBucketIndex、CommandStream.Profile（含 `--matrix`、`--lifecycle` 与 `compare.py`）、三个 ValueLab；已删 harness 的替代工具） | `kb-perf-harnesses.md` |
| samples/BulletLockstep.Demo（多 host 弹幕游戏集成测试） | `kb-bullet-lockstep-demo.md`（9 个 slice（2-10）：placeholder lockstep / archetype 迁移 / 显式 Boss 场景清理 / chunked / 持久化 / 回滚 / 重连追帧；不是全部公共能力的穷尽证明） |

## 快速入口

**第一次接触**：
1. **先读 `kb-design-rationale.md`** — 10 分钟理解 "为什么长这样"，以及为什么常见优化提案都已被拒绝
2. **术语不认识** → `kb-glossary.md`
3. **仓库入口** → `kb-repo-overview.md`
4. **整体架构** → `kb-architecture-review.md`
5. **ECS 运行时** → `kb-core-ecs.md`

**在想"能不能这样改"之前**：先查 `kb-design-rationale.md` §2（子系统的替代方案）和 §3（常见误判优化），很大概率已经被评估过并拒绝了。

**性能 / 回归**：
- **不知道该跑哪个 perf 工具** → `kb-perf-harnesses.md`（消歧矩阵）
- **CPU 采样定位热点** → `kb-profiling-workflow.md`
- **固定时长吞吐量对比** → `kb-throughput-workflow.md`
- **多 host 弹幕游戏集成测试** → `kb-bullet-lockstep-demo.md`
- **回归门禁** → `kb-hero-pipeline-regression.md`
- **Watch API 专项吞吐/分配** → `kb-change-tracking.md`（WatchApi.Perf 段）
- **Cache/内存优化** → `kb-cache-optimization.md`

**确定性 / 选型**：
- **确定性审计报告（选型必读）** → `kb-determinism-proof.md`（10 维审计 + v5 canonical persistence + 实证数据与边界）
- **ECS 横向对比** → `kb-ecs-comparison.md`
- **设计决策总纲** → `kb-design-rationale.md`

**帧同步 / 网络**：
- **端到端帧同步指南、单端断线重连与追帧** → `kb-lockstep-playbook.md`
- **多 host lockstep 收敛验证** → `kb-lockstep-soak.md`
- **CommandStream** → `kb-command-stream.md`
- **Deferred Create 多 host 设计** → `kb-deferred-create-design.md`
- **Checksum 双模式** → `kb-snapshot-persistence.md`（Checksum 双模式段）
- **状态诊断（diff/校验/探查）** → `kb-ecs-diagnostics.md`

**存储 / 查询**：
- **Chunk 存储** → `kb-chunk-storage.md`
- **Query 失效机制** → `kb-query-invalidation.md`
- **并行 Query** → `kb-parallel-query.md`
- **内置层级移除 / 旧数据迁移** → `kb-hierarchy-runtime.md`
- **SQL 风格 / 声明式查询是否值得做** → `kb-query-language-value.md`（合成策略证据、GodBrave 真实需求与编译总账；不是已实现的语言 API）

**反应式 / 变更追踪**：
- **变更追踪（渲染层反应式）** → `kb-change-tracking.md`（World.Watch pull-event 模型：ChangeWatch/TransitionWatch Snapshot+Diff；为什么不是 push event 见 `kb-design-rationale.md` §3.10）

**持久化 / 状态复制**：
- **Archive/Snapshot** → `kb-snapshot-persistence.md`

**测试**：
- **测试组织** → `kb-test-workflow.md`
- **ECS 对比基准** → `kb-ecs-comparison.md`、`kb-gameticksim-scenarios.md`、`kb-commandstream-game-perf.md`

**通用**：
- **排查行为偏差** → 各模块页的 `坑点` + 对应测试文件
- **理解"为什么边界这么划"** → 各模块页的 `决策`

- **架构变更历史** → `kb-changelog.md`（按日期倒序的架构变更与知识库校准事件）
- **加固路线图（必读）** → **`kb-hardening-roadmap.md`**（系统性攻击面分析 + M1–M9 里程碑；代码已全部落地，页面保留当时的攻击面与验证证据，行号/符号是历史快照）
- **新增知识页** → 先看 `.knowledge/_template.md` 模板，再挂到上面的地图，再写模块正文
