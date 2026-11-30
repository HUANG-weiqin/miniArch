---
title: Test Workflow
module: MiniArch.Tests
description: How the test suite, query profiling, snapshot benchmarks, and structural-change benchmarks are organized and how to run them
updated: 2026-11-30
---
# Test Workflow

## 这个模块是干什么的

- 验证 ECS core 的行为，作为 typed-column / direct-index 重构后的行为回归网
- 覆盖实体生命周期、chunk 存储、结构迁移和 query
- ~~为 `CreateMany` 单独区分 append-only、recycled ids、mixed ids 三类场景~~（`CreateMany` 已移除）
- 提供 query 采样 profiling 的独立入口、固定时长 throughput runner、snapshot save/load benchmark
- 用复杂 archetype 分布覆盖 query filter + traversal 的热路径

## 测试组织

按目录分组，每组简要描述覆盖范围。具体文件列表会随开发变化，本表只维护分组级别描述，详细文件以 `tests/MiniArch.Tests/` 实际目录为准。7.0 之后新增的 `CommandTimelineTests`、`FreeListAndDestroyScratchTests`、`HardeningEdgeCaseTests`、`NestedEntityComponentTests`、`QueryOrderingTests`、`MultiWorldCreateArchetypeCacheTests`、`RestoreCreateArchetypeCacheTests`、`UserApi/FrameLookupTests`、`UserApi/ComponentBucketQueryTests` 归入上表对应分组，不在此重复列行。

> `tools/scripts/benchmark.ps1` 默认注入 `--filter *`；`MiniArch.Benchmarks` 的 `command-buffer` 分派需要 `args[0] == "command-buffer"`，所以走脚本默认参数时不会进入该分支——要跑它请直接用 `dotnet run -c Release --project tests/MiniArch.Benchmarks -- command-buffer ...`。

| 分组 | 覆盖范围 |
|---|---|
| **Core/** | |
| `WorldLifecycleTests` | 实体生命周期、version、free-list、EnsureCapacity、CreateEmpty、带组件 Create\<T...\>、GetSingleton\<T\>() |
| `WorldStructuralChangeTests` | Add/Set/Remove/Destroy 的 structural semantics |
| `ArchetypeStatsTests`（原 `WorldStatsTests`） | `GetArchetypeStats()` 诊断快照（`WorldStats`/`GetStats` 已于 2026-11-30 删除） |
| `ArchetypeCapacityTests` | flat 容量夹到一段、晋升只分配需要的段、Clone/Load 保持 chunk 布局 |
| `ChunkLayoutParityTests` | 逐行 Create / Submit / Replay / Clone / Load 的非空 chunk 布局一致（空尾段不比较） |
| `EntityLivenessTests` | `TryGetLocation`/`RequireLocation` 三分诊断消息（从未创建 / slot 空 / 版本已更新） |
| `EntityTests` | Entity 句柄契约 |
| `EntitySlotTests` | EntitySlot 分配/回收契约 |
| `ChunkTests` | 存储密度、并发只读、引用类型列清尾槽位 |
| `ChunkColumnIndexTests` | Column index 查找正确性 |
| `ArchetypeTests` | chunk 复用、non-full chunk tracking、chunked 模式、`RemoveAt(row, records)` 修正被移动 record、`CacheEdge` 双向 |
| `ComponentSchemaTests` | ComponentSchema 构造/比较 |
| `ComponentRegistryTests` | Registry 注册/查找 |
| `SignatureTests` | Signature 构造/比较/Contains |
| `QueryTests` | 缓存与并发读取、冷热路径 |
| `QueryFilterTests` | 链式 filter 和 builder 契约 |
| `QueryComponentSetTests` | ComponentSet 创建/排序契约 |
| `ParallelQueryTests` | ForEachChunk / ForEachChunkParallel 安全性、按行分区（`ForEachChunkParallel_splits_by_rows_and_skips_empty_views`）、单分区也包 `AggregateException` |
| `ParallelQueryAllocationTests` | 独立进程全线程 0 B、嵌套、同步 join/异常复用、线程池容量、上下文及引用生命周期 |
| `EntityAccessorTests` | EntityAccessor ref struct 契约 |
| `CommandStreamTests` | Submit/Snapshot、cross-world replay、concurrent recording、Clone、struct 缩小后的正确性、SwapOutState 字段分类契约 |
| `CommandBufferParityTests` | MiniArch/Arch 共享结构命令 parity（文件名沿用历史，实际比对的是 CommandStream） |
| `CommandBufferGamePerfTests` | 真实游戏循环稳态 perf（CommandStream） |
| `FrameDeltaTests` | FrameDelta 创建、序列化、等号/哈希、复用 target 几何增长（`BUG_reused_SnapshotInto_target_grows_geometrically`） |
| `FrameDeltaDeterminismTests` | 跨 world replay 决定性（相同 delta → 相同最终状态）；Submit 与 Replay 收敛 |
| `FrameDeltaAttackSurfaceTests` | 非法/边界 delta 的容错与防御 |
| `SubmitReplayParityTests` | Submit → Replay 字节级 parity |
| `SubmitReplayRestoreParityTests` | 三路收敛（9 种模式）字节级 checksum 一致 |
| `ChangeTrackingInfrastructureTests` | ChangeTracking 内部基础设施契约 |
| `ChangeTrackingReplayTests` | 变化追踪 replay 的正确性 |
| `EntityCloneTests` | 单实体组件 Clone 语义（旧子树克隆测试退役） |
| `ThroughputRunnerTests` | 参数解析和汇总契约 |
| `QueryProfilingRunnerTests` | Profiling runner 构造契约 |
| `ComplexQueryBenchmarkScenarioTests` | Benchmark world shape 和命中比例 |
| `IntegrationTests` | 最完整的端到端例子 |
| `TrickyEdgeCaseTests` | 边界/边缘情况；DEBUG 安全检查 |
| `RobustnessTests` | 异常路径和错误输入的健壮性 |
| `IntMathTests` | 整数平方根 `IntMath.Isqrt` 边界覆盖 |
| **Persistence/** | |
| `WorldSnapshotTests` | Round-trip、free slot version、unsupported component、Tier 1 in-memory rollback、CaptureState 摊销增长 |
| `V5FormatSentinelTests` | v5 格式哨兵：钉住 Save 字节（fixture `V5FormatSentinel.snapshot`）与两个 checksum 的绝对值；只在有意改格式时用 `MINIARCH_V5_SENTINEL_OUT` 重生成（见 `kb-snapshot-persistence.md`） |
| `WorldCloneTests` | 内存直拷克隆 |
| `WorldDiffTests` | World diff 生成/应用契约；padding/bool 与 checksum 同一值语义 |
| `NetworkSyncTests` | 网络同步场景的 delta 交换 |
| `ChangeTrackingSnapshotTests` | 变化追踪 + 快照的组合 |
| **PropertyBased/** | |
| `SerializationRoundtripPropertyTests` | FsCheck 属性测试：Save/Load roundtrip canonical checksum |
| `ReplayConvergencePropertyTests` | FsCheck：随机操作序列 replay 收敛 |
| `KnownLimitationTests` | FsCheck：已知限制的文档化行为 |
| **UserApi/** | |
| `UserQueryTests` | 普通 API 契约、OrderByEntityId/OrderByComponent |
| `WatchApiTests` | Watch/ChangeWatch/TransitionWatch 发布验证（恒等 handler 实现 `IChangeHandler<T, T>` + 恒等 `Project`） |
| `WatchProjectedTests` | 投影 `ChangeWatch<TComponent, TValue, THandler>` 行为契约（2026-11-30 起与恒等 watch 是同一个类，成对的 BUG 测试可在第三波合并） |
| `ChangeQueryTests` | ChangeQuery 构造/过滤/迭代 |
| `ChangeQueryFilterTests` | ChangeQuery 链式 filter 契约 |
| **Diagnostics/** | |
| `WorldValidatorTests` | World 一致性校验 |
| `WorldDigestTests` | World digest 计算/比较 |
| `EntityDumpTests` | Entity 内容 dump |
| **根目录** | |
| `PublicApiSentinelTests` | 公共 API 冻结哨兵（层级 API 删除是有意变更；基线由核心迁移同步） |
| `CrossFeatureParityTests` | M3 交叉特性矩阵 |
| ~~`Core/DebugMetricsTests.cs`~~ | **已删除** — DebugMetrics 子系统已移除 |

旧 `ChildrenEnumerableTests`、父子遍历/级联/子树克隆断言属于退役能力，不作为当前必跑的 API 测试入口；历史事实与迁移见 `kb-hierarchy-runtime.md`。非层级生命周期、普通 `Entity` 引用、placeholder、Query 与 Snapshot/Replay 覆盖仍须保留。

## 并行分配测试的进程边界

- `GC.GetTotalAllocatedBytes(true)` 会包含当前进程的所有托管线程；xUnit collection 禁止并行不等于停止 VSTest 的后台活动。计量库的跨线程分配时，不能把整个测试宿主视为无分配环境。
- `MiniArch.Tests` 已由 Test SDK 生成为可执行 DLL；关闭 SDK 的空 `GenerateProgramFile`，由 `Program.cs` 提供窄入口。9 个分配测试启动同一 DLL 的独立进程，直接执行原测量主体，不再运行 VSTest；其余语义测试仍用原宿主。
- 每个子进程仍测所有线程、严格要求 0 B，保留原预热与行覆盖断言；失败输出/退出码传回原用例，未知参数、异常、超时都失败。子进程不是 `dotnet test`，不重复引入测试宿主；不新增测量项目或放宽阈值。
- 正常全套命令不变。单独检查某条测量（先 Release build）可用：

```bash
dotnet tests/MiniArch.Tests/bin/Release/net8.0/MiniArch.Tests.dll --parallel-query-allocation matrix 3 struct
dotnet tests/MiniArch.Tests/bin/Release/net8.0/MiniArch.Tests.dll --parallel-query-allocation nested
```

实现与历史证据见 `kb-parallel-query.md`；不能把独立用例通过替代整个 suite 的结果。

### 已知间歇失败：route 2 零分配用例（2026-11-30 所有者决定不调查）

- `ParallelQueryAllocationTests.BUG_parallel_query_steady_state_allocates_zero_bytes(route: 2, useStruct: False)`（子进程 `matrix 2 delegate`）偶发测得 776 B；2026-11-30 也见过一次 `useStruct: True`（`matrix 2 struct`）失败。基线 `eba36f0` 上同样 5/15 失败，与存储/CommandStream/按行分区改动无关。
- **处理规则**：整套 Release 运行中只有这一条失败时，单独重跑该用例（或重跑整套）；重跑通过即视为已知 flake，不阻塞提交。其他任何用例失败、或它连续重跑仍失败，按真实失败处理。不得为它放宽 0 B 断言。所有者 2026-11-30 决定暂不定位；若日后要修，定位方法见 `kb-code-review-findings.md`"当前未修风险"。

### 并行测试的回调次数只能按按行分区规则推导

- 2026-11-30 起 `ForEachChunkParallel` 按行分区：`g = ceil(R / ProcessorCount)`，每个非空 view 切成 `ceil(view.Count / g)` 片，空 view 不回调。**期望回调次数 = Σ ceil(view.Count / g)（只数非空 view）**，与 view 数无关。
- 不要写"回调次数 == chunk 数 / view 数"：`ParallelQueryAllocationTests` 的 route 3 夹具建 `max(2, P)` 个段，但行全在段 0，其余是空 view；旧断言只在 P ≥ 2 时凑巧成立，`ProcessorCount == 1`（`DOTNET_PROCESSOR_COUNT=1` 或 1 vCPU 容器）时失败。`354f9ad` 已改为由探针统计实际外层回调次数（`OuterCalls`）并断言 `InnerRows == OuterCalls × innerRows`。
- 需要"多个 view"的用例应断言 `GetChunks()` 的形状和行覆盖，而不是回调次数（见 `ForEachChunkParallel_handles_chunked_mode_multiple_segments`）。

## PublicApiSentinel

**What failure means:** The test reflects MiniArch's public API surface and compares it against the checked-in baseline file `tests/MiniArch.Tests/PublicApiBaseline.txt` (copied to the test output by `MiniArch.Tests.csproj`; a missing file fails explicitly instead of falling back to an embedded copy). A failure means the public API surface has changed (types, methods, properties, fields, etc.).

**Accidental API change => revert source change:** If you did not intend to change the public API, revert the source change that caused the failure.

**Intentional API change requires human approval then regenerate baseline:** If the change is intentional, get human approval, then regenerate the baseline:

1. Set environment variable `GENERATE_API_BASELINE=1`.
2. Run `dotnet test -c Release --filter "PublicApiSentinel"`.
3. The test generates `PublicApiBaseline.txt` in the test output directory.
4. Copy that generated file over the checked-in `tests/MiniArch.Tests/PublicApiBaseline.txt`.
5. Commit the updated baseline with your intentional API change.

## 决策

- 每个核心概念一个测试文件
- 集成测试只保留一条完整迁移路径
- 结构变化测试必须保留 `Set` 的 in-place 语义断言
- command buffer 测试需要锁定 recording 不提前发布 layout 变化
- ~~CreateMany benchmark 必须把 fresh append-only、recycled ids、mixed ids 分开跑~~（`CreateMany` 已移除）
- query 并发测试必须覆盖热缓存和冷首次 materialize 两类场景
- 零分配测试的 warmup 必须循环 ≥10 次（避免 Tier 1 升级的假分配）
- 发布审计运行 `dotnet list miniArch.sln package --vulnerable --include-transitive`；测试工程使用 xunit 2.9.3+，避免旧 xunit 经 `NETStandard.Library 1.6.1` 带入已公告的 `System.Net.Http` / `System.Text.RegularExpressions 4.3.0`

## 认知模型

- 运行时行为的安全网

## 入口

- 第一次读：`IntegrationTests.cs` → `CommandStreamTests.cs` → `WorldStructuralChangeTests.cs`
- 修 bug：对应功能的测试文件
- 运行测试：`tools/scripts/test.ps1` 或 `dotnet test`
- 依赖漏洞：`dotnet list miniArch.sln package --vulnerable --include-transitive`
- 运行 benchmark：`tools/scripts/benchmark.ps1` — 或 `dotnet run --project tests\MiniArch.Benchmarks -c Release -- command-buffer`

## 坑点

- 只跑局部测试不看整体迁移可能破坏；跑完 `CommandStreamTests` 还必须回归 lifecycle / structural-change / query
- `Remove` 只快不一定是好事——需确认 archetype 在复用已有空 chunk
- `Create` 只看时间不看 entity metadata 扩容分配可能漏掉问题
- `Set` 相关测试要先确认核心是否已切到 typed-column
- 混合 benchmark 必须用固定种子保证 MiniArch 和 Arch 输入一致
- complex query benchmark 如果从空实体逐组件 `Add` 到终态，会残留大量空 archetype
- snapshot benchmark 不能把 world 构建或 byte[] 预生成算进 save/load 时间
- warmed query benchmark 需要 setup 阶段先 materialize 匹配 archetype
- `FrameDelta` 跨 world replay 要求双方从同一初始态按相同 frame 顺序推进
- 测试名要稳定，方便 agent 用 `--filter` 定位
- 无限循环/死锁 witness 若用 `Task.Run + Wait(timeout)`，在 solution 多 testhost 并行占满 ThreadPool 时会误报；使用 `TaskCreationOptions.LongRunning` 的独立线程执行被测操作，timeout 只裁决真实无进展
- DebugMetrics 相关测试已全部删除，不应再引用
- 2026-11-30 删除的 API 的测试已删除或改写：`CreateMany*`、混用 entity-id 模式的三个 BUG 测试、`FromWire_*`（改名 `Deserialize_*`，测试侧用 `TestDelta.FromWire` / `FrameDeltaTestExtensions.HasEntity` helper）、`TrySetBit_*`（改名 `MaskBuilder_TrySet_*`）、`Destroy_with_huge_entity_id_does_not_oom_in_prescan`（改名 `Replay_destroy_with_huge_entity_id_is_a_noop`）、`BUG_Replay_existing_reservation_does_not_double_count_reserved_entity`（反转为 `Contract_real_id_self_replay_is_rejected_before_any_mutation`）。新测试不要再写 producer 自我 Replay real-id delta 的流程，用 `Submit` 或 Replay 进 `WorldClone`
- 构造 CommandStream 用 `new CommandStream(world, deferredEntities: true)`；对象初始化器 `{ DeferredEntities = ... }` 已不能编译
- `tools/perf/FrameReadModels.ValueLab` 与 `tools/perf/ManagedEntityMap.ValueLab` 不在 `miniArch.sln` 内，且从 `acc07a1` 起就因调用已删除的无参 `World.Create()` 编译失败（CS1501）；与 2026-11-30 改动无关
