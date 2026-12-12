---
title: Test Workflow
module: MiniArch.Tests
description: How the MiniArch.Tests suite is organized (one file per concept, depends only on src/MiniArch), the public API sentinel and its regeneration command, solution membership, and how to run tests and benchmarks
updated: 2026-12-12
---
# Test Workflow

## 这个模块是干什么的

- `tests/MiniArch.Tests`：ECS core 的行为回归网，覆盖实体生命周期、chunk 存储、结构迁移、query、CommandStream/FrameDelta、持久化、Watch 与诊断
- **只引用 `src/MiniArch`**（2026-11-30）：benchmark runner、跨库 parity 与 perf 场景不在这里测；它们属于 `tests/MiniArch.Benchmarks` / `tools/perf`（见 `kb-perf-harnesses.md`、`kb-throughput-workflow.md`、`kb-profiling-workflow.md`）
- `Persistence/LockstepCheckpointTests.cs` 测物理行、回收、追帧和格式互拒；`SnapshotWriteBufferingTests.cs` 测边界、CRC/SHA、异常和重入。多 host 恢复另跑 BulletLockstep Slice 10。
- 公共 API 冻结哨兵（`PublicApiSentinelTests`）与 v5 字节哨兵（`V5FormatSentinelTests`）
- 这个模块不负责：性能门禁（`HeroComing.Perf`）、长周期随机验证（`kb-soak-test.md`、`kb-lockstep-soak.md`）

## 架构

- 核心组成：
  - 测试项目 `tests/MiniArch.Tests`（只引用 `src/MiniArch`），按目录分组：`Core/`、`Persistence/`、`PropertyBased/`、`UserApi/`、`Diagnostics/` 与根目录，见"测试组织"。
  - 两个签入的哨兵：公共 API 面（`PublicApiBaseline.txt`，见"PublicApiSentinel"）与 v5 字节（`V5FormatSentinelTests`，见 `kb-snapshot-persistence.md`）。
  - 构建约束：`miniArch.sln` 收进每个被跟踪的 csproj，`tools/scripts/build.ps1` 强制，见"解决方案成员与构建"。
- 数据流 / 控制流：
  - `dotnet test` 在 VSTest 宿主里跑语义测试；9 个零分配测试改由同一 DLL 的独立子进程测量，结果与退出码传回原用例，见"并行分配测试的进程边界"。

### 测试组织

按目录分组，每组简要描述覆盖范围。本表只维护分组级别描述，详细文件以 `tests/MiniArch.Tests/` 实际目录为准。7.0 之后新增的 `CommandTimelineTests`、`FreeListAndDestroyScratchTests`、`HardeningEdgeCaseTests`、`NestedEntityComponentTests`、`QueryOrderingTests`、`MultiWorldCreateArchetypeCacheTests`、`RestoreCreateArchetypeCacheTests`、`UserApi/FrameLookupTests`、`UserApi/ComponentBucketQueryTests` 归入对应分组，不在此重复列行。

| 分组 | 覆盖范围 |
|---|---|
| **Core/** | |
| `WorldLifecycleTests` | 实体生命周期、version、free-list、EnsureCapacity、CreateEmpty、带组件 Create\<T...\>、GetSingleton\<T\>()、单字节列原型越过初始容量（`BUG_*_grows_past_initial_capacity`） |
| `WorldStructuralChangeTests` | Add/Set/Remove/Destroy 的 structural semantics；`EntityRecord.RowIndex` 全局性的主守卫 |
| `ArchetypeStatsTests` | `GetArchetypeStats()` 诊断快照 |
| `ArchetypeCapacityTests` | flat 容量夹到一段、晋升只分配需要的段、Clone/Load 保持 chunk 布局 |
| `ChunkLayoutParityTests` | 逐行 Create / Submit / Replay / Clone / Load / RestoreState 的非空 chunk 布局一致，是当前行数的函数（缩小后也成立；空尾段不比较） |
| `ChunkedRowMoveTests` | chunked 存储的跨 chunk 行移动：dense span 批量删除用末 chunk 的行填 chunk 0 的洞（> 8 个 handle）、`World.Clone(Entity)` 触发晋升时拷全部列 |
| `PlaceholderMapReuseTests` | 池化的 Submit resolve map / Replay placeholder map 在刷怪波之后只重置、只读本帧前缀（`BUG_*_after_a_spawn_wave_*`，反射读 `_resolveMap` / `_replayMapCount`） |
| `ArchetypeTests` | chunk 复用、chunked 模式、`RemoveAt(row, records)` 修正被移动 record、`CacheEdge` 双向、`CopyRowsFrom_*`、并行读者按 chunk 读（`Parallel_readers_see_complete_chunked_entity_storage`） |
| `ArrayGrowthTests` | 追加缓冲唯一增长策略：最小长度、翻倍、`Array.MaxLength` 上限、保留内容 |
| `EntityLivenessTests` | `TryGetLocation`/`RequireLocation` 三分诊断消息（从未创建 / slot 空 / 版本已更新） |
| `EntityTests` | Entity 句柄契约 |
| `EntitySlotTests` | EntitySlot 分配/回收契约 |
| `ChunkTests` | 存储密度、并发只读、引用类型列清尾槽位 |
| `ChunkColumnIndexTests` | Column index 查找；`GetSpan` 缺组件在 Release 两种模式都抛 `IndexOutOfRangeException`（`#if !DEBUG`） |
| `ComponentSchemaTests` | ComponentSchema 构造/比较 |
| `ComponentRegistryTests` | Registry 注册/查找 |
| `SignatureTests` | Signature 构造/比较/Contains |
| `QueryTests` | 缓存与并发读取、冷热路径 |
| `QueryFilterTests` | 链式 filter 和 builder 契约；类型集合经 internal `GetRequiredTypes()` 等读取；等价描述共享同一 cache（`Assert.Same`） |
| `QueryComponentSetTests` | ComponentSet 创建/排序契约 |
| `QueryOrderingTests` | 默认 Query 顺序契约（内部入口用 `World.GetOrCreateQueryCache`） |
| `ParallelQueryTests` | ForEachChunk / ForEachChunkParallel 安全性、按行分区（`ForEachChunkParallel_splits_by_rows_and_skips_empty_views`）、单分区也包 `AggregateException` |
| `ParallelQueryAllocationTests` | 独立进程全线程 0 B、嵌套、同步 join/异常复用、线程池容量、上下文及引用生命周期 |
| `EntityAccessorTests` | EntityAccessor ref struct 契约 |
| `CommandStreamTests` | Submit/Snapshot、cross-world replay、concurrent recording、Clone、struct 缩小后的正确性 |
| `FrameDeltaTests` | FrameDelta 创建、序列化、等号/哈希、复用 target 几何增长（`BUG_reused_SnapshotInto_target_grows_geometrically`） |
| `FrameDeltaDeterminismTests` | 跨 world replay 决定性（相同 delta → 相同最终状态）；Submit 与 Replay 收敛 |
| `FrameDeltaAttackSurfaceTests` | 非法/边界 delta 的容错与防御 |
| `HardeningEdgeCaseTests` | 内存安全边界；未经 Validate 的超大 id Replay 只钉内存安全（抛错、不是 OOM、`EntityCapacity < id`），不钉异常类型 |
| `SubmitReplayParityTests` | Submit → Replay 字节级 parity |
| `SubmitReplayRestoreParityTests` | 三路收敛（9 种模式）字节级 checksum 一致 |
| `EntityCloneTests` | 单实体组件 Clone 语义（旧子树克隆测试退役） |
| `IntegrationTests` | 端到端场景，只走公共 API（`Has`/`Get`、`foreach` Query、`GetChunks`/`GetSpan`）；不再检查 archetype 内部 |
| `TrickyEdgeCaseTests` | 边界/边缘情况；DEBUG 安全检查；`Query_GetChunks_yields_a_chunk_for_a_matching_entity` |
| `RobustnessTests` | 异常路径和错误输入的健壮性 |
| **Persistence/** | |
| `WorldSnapshotTests` | Round-trip、free slot version、unsupported component、Tier 1 in-memory rollback、CaptureState 摊销增长、`Snapshot_load_rejects_invalid_initial_archetype_capacity` |
| `V5FormatSentinelTests` | v5 格式哨兵：钉住 Save 字节（fixture `V5FormatSentinel.snapshot`）与两个 checksum 的绝对值；只在有意改格式时用 `MINIARCH_V5_SENTINEL_OUT` 重生成（见 `kb-snapshot-persistence.md`） |
| `WorldCloneTests` | 内存直拷克隆 |
| `WorldDiffTests` | World diff 生成/应用契约；padding/bool 与 checksum 同一值语义 |
| `NetworkSyncTests` | 网络同步场景的 delta 交换 |
| `ChangeTrackingSnapshotTests` | Watch + 快照/回滚的组合 |
| **PropertyBased/** | |
| `SerializationRoundtripPropertyTests` | FsCheck 属性测试：Save/Load roundtrip canonical checksum |
| `ReplayConvergencePropertyTests` | FsCheck：随机操作序列 replay 收敛 |
| `KnownLimitationTests` | FsCheck：已知限制的文档化行为 |
| **UserApi/** | |
| `UserQueryTests` | 普通 API 契约、OrderByEntityId/OrderByComponent（相等键按 `Entity.Id`：`BUG_OrderByComponent_ties_*`；空原型缺排序键不抛：`BUG_OrderByComponent_ignores_empty_archetypes_without_the_key`；重复枚举零分配） |
| `ChangeWatchTests` | 唯一的值 watch `ChangeWatch<TComponent, TValue, THandler>`：恒等与投影 handler、显式 filter、recycled entity、replay baseline（如 `BUG_Replay_existing_entity_add_then_set_tracks_value_from_add_baseline`） |
| `TransitionWatchTests` | `TransitionWatch` 进出成员、filter、recycled entity、重入 |
| **Diagnostics/** | |
| `WorldValidatorTests` | World 一致性校验 |
| `WorldDigestTests` | World digest 计算/比较 |
| `EntityDumpTests` | Entity 内容 dump |
| **根目录** | |
| `PublicApiSentinelTests` | 公共 API 冻结哨兵，含构造函数（见下节） |
| `CrossFeatureParityTests` | M3 交叉特性矩阵 |

旧 `ChildrenEnumerableTests`、父子遍历/级联/子树克隆断言属于退役能力，不作为当前必跑的 API 测试入口；历史事实与迁移见 `kb-hierarchy-runtime.md`。

**测试辅助**（`Core/TestSupport/`）：`FrameDeltaTestExtensions.Ops(this FrameDelta)` 是唯一的 delta 投影（走真实 decoder，返回 `(DeltaOpKind Kind, Entity Entity)` 列表，未知 op 抛错；`HasEntity` 基于它），`TestDelta.FromWire` 仍在；`ArchetypeTestExtensions.GetEntities` 把原型各 chunk 的实体拷成一个数组（生产代码按 chunk 读，不再有这个方法）。旧的 typed payload decoder 与 `TestRecordStructs` 已删除。

**2026-11-30 删除/合并的测试文件**（防止按旧名搜索）：
- 合并进 `UserApi/ChangeWatchTests` / `UserApi/TransitionWatchTests`（99 个测试 → 62 个，`BUG_` 名全部保留）：`WatchApiTests`、`WatchProjectedTests`、`ChangeQueryTests`、`ChangeQueryFilterTests`、`Core/ChangeTrackingInfrastructureTests`、`Core/ChangeTrackingReplayTests`
- 随 MiniArch.Tests 只依赖 `src/MiniArch` 删除（它们测的是 tooling 或 sample，不是库；此前测试项目为它们引用了 `CommandBufferGame.Perf` exe、`BulletLockstep.Demo` sample 与带 Arch/DefaultEcs/Friflo 的 SharedInfrastructure）：`ThroughputRunnerTests`、`QueryProfilingRunnerTests`、`ComplexQueryBenchmarkScenarioTests`、`CommandBufferParityTests`（连同 SharedInfrastructure 的 `CommandBufferSharedScenarios`）、`CommandBufferGamePerfTests`、`IntMathTests`。**接受的覆盖损失**：runner 参数解析、sample 的 `IntMath.Isqrt` 长区间回归、MiniArch vs Arch 的 CommandStream 交叉 oracle；库语义仍由显式期望的测试覆盖
- `ChunkTests` 里两个用反射钉私有字段名的测试（字段改名后"不存在"断言会空过）

### 解决方案成员与构建

- `miniArch.sln` 包含**每个**被 git 跟踪的 csproj（2026-12-12 共 22 个：src、tests、`tools/perf` 下全部项目、`soak` 文件夹下的 `MiniArch.Soak` 与 `MiniArch.LockstepSoak`、samples）。`tools/scripts/build.ps1` 在构建前比对 `git ls-files *.csproj` 与 `dotnet sln list`，缺一个就失败；新增项目必须 `dotnet sln miniArch.sln add`。
- 因此 `dotnet build miniArch.sln -c Release` 会编译全部 perf/soak/sample 项目（0 warning 是合同）；`dotnet test` 只运行测试项目。
- `tools/scripts/deadcode.ps1`（无参数，不需要 ripgrep）：对每个被跟踪的 `.cs` 读一遍，剥离普通字符串与 `//` 注释后建整词出现索引；候选是 `src/` 下的类型与方法。输出三组：`UNUSED`（退出码 1）、`TEST-ONLY` internal、`NO IN-REPO CALLER` public（仅供参考）。它按名字匹配，同名成员分不开，所以干净结果不是证明——删除后的编译才是。未用的 private 成员已经是构建错误（`Directory.Build.props` 把 IDE0051/IDE0052 设为错误），脚本不再做 `/warnaserror` 重建。

### 并行分配测试的进程边界

- `GC.GetTotalAllocatedBytes(true)` 会包含当前进程的所有托管线程；xUnit collection 禁止并行不等于停止 VSTest 的后台活动。计量库的跨线程分配时，不能把整个测试宿主视为无分配环境。
- `MiniArch.Tests` 已由 Test SDK 生成为可执行 DLL；关闭 SDK 的空 `GenerateProgramFile`，由 `Program.cs` 提供窄入口。9 个分配测试启动同一 DLL 的独立进程，直接执行原测量主体，不再运行 VSTest；其余语义测试仍用原宿主。
- 每个子进程仍测所有线程、严格要求 0 B，保留原预热与行覆盖断言；失败输出/退出码传回原用例，未知参数、异常、超时都失败。子进程不是 `dotnet test`，不重复引入测试宿主；不新增测量项目或放宽阈值。
- 正常全套命令不变。单独检查某条测量（先 Release build）可用：

```bash
dotnet tests/MiniArch.Tests/bin/Release/net8.0/MiniArch.Tests.dll --parallel-query-allocation matrix 3 struct
dotnet tests/MiniArch.Tests/bin/Release/net8.0/MiniArch.Tests.dll --parallel-query-allocation nested
```

实现与历史证据见 `kb-parallel-query.md`；不能把独立用例通过替代整个 suite 的结果。

#### 已知间歇失败：route 2 零分配用例（2026-11-30 所有者决定不调查）

- `ParallelQueryAllocationTests.BUG_parallel_query_steady_state_allocates_zero_bytes(route: 2, useStruct: False)`（子进程 `matrix 2 delegate`）偶发测得 776 B；2026-11-30 也见过一次 `useStruct: True`（`matrix 2 struct`）失败。基线 `eba36f0` 上同样 5/15 失败，与存储/CommandStream/按行分区改动无关。
- **处理规则**：整套 Release 运行中只有这一条失败时，单独重跑该用例（或重跑整套）；重跑通过即视为已知 flake，不阻塞提交。其他任何用例失败、或它连续重跑仍失败，按真实失败处理。不得为它放宽 0 B 断言。所有者 2026-11-30 决定暂不定位；若日后要修，定位方法见 `kb-code-review-findings.md`"当前未修风险"。

#### 已知间歇失败：World 批量 Destroy/Create 零分配用例（2026-11-30 首见，未定位）

- `FreeListAndDestroyScratchTests.Warm_repeated_batch_destroy_and_create_does_not_allocate` 在整套 Release 运行中 14 次失败 2 次，测得 4024 B（期望 0）；单独跑该类 8/8 通过。用例只调 `World.Destroy(Entity[])`/`World.Create`，而当时的改动（CommandStream 第二轮简化）对 World 只改了 XML，所以不是那次改动引入。
- **处理规则**同上一条：整套运行中只有它失败时重跑；不得放宽 0 B 断言。来源未定位，见 `kb-code-review-findings.md`"当前未修风险"。

#### 并行测试的回调次数只能按按行分区规则推导

- 2026-11-30 起 `ForEachChunkParallel` 按行分区：`g = ceil(R / ProcessorCount)`，每个非空 view 切成 `ceil(view.Count / g)` 片，空 view 不回调。**期望回调次数 = Σ ceil(view.Count / g)（只数非空 view）**，与 view 数无关。
- 不要写"回调次数 == chunk 数 / view 数"：`ParallelQueryAllocationTests` 的 route 3 夹具建 `max(2, P)` 个段，但行全在段 0，其余是空 view；旧断言只在 P ≥ 2 时凑巧成立，`ProcessorCount == 1`（`DOTNET_PROCESSOR_COUNT=1` 或 1 vCPU 容器）时失败。`354f9ad` 已改为由探针统计实际外层回调次数（`OuterCalls`）并断言 `InnerRows == OuterCalls × innerRows`。
- 需要"多个 view"的用例应断言 `GetChunks()` 的形状和行覆盖，而不是回调次数（见 `ForEachChunkParallel_handles_chunked_mode_multiple_segments`）。

### PublicApiSentinel

**结论**：哨兵把 MiniArch 的公共 API 面（类型、**构造函数**、方法、属性、字段、事件、泛型约束）反射成文本，与签入的 `tests/MiniArch.Tests/PublicApiBaseline.txt` 比较（`MiniArch.Tests.csproj` 把它拷到测试输出目录；文件缺失直接失败，不回退到内嵌副本）。失败 = 公共 API 面变了。

- **构造函数自 2026-11-30 起被记录**：之前对所有成员用 `!IsSpecialName` 过滤，而每个 `.ctor` 都带 specialname，所以 baseline 里从来没有构造函数，`CommandStream(World, bool)`、`World(int, int)` 的变化都不会让哨兵失败（`BUG_PublicApi_surface_records_public_constructors`）。现在构造函数用 `GetConstructors(Public | Instance)` 单独收集，`!IsSpecialName` 只用于方法；baseline 多了 8 行 `Constructor:`。参数名也在行里（例如 `World(System.Int32 initialArchetypeCapacity = 128, ...)`），所以命名参数改名同样会被抓到。
- **意外变更 → 回退源码改动。**
- **有意变更 → 经人工批准后重生成 baseline：**

```powershell
# PowerShell
$env:GENERATE_API_BASELINE=1; dotnet test tests/MiniArch.Tests -c Release --filter "FullyQualifiedName~PublicApiSentinel"; Remove-Item Env:GENERATE_API_BASELINE
Copy-Item tests/MiniArch.Tests/bin/Release/net8.0/PublicApiBaseline.txt tests/MiniArch.Tests/PublicApiBaseline.txt
```

```bash
# bash
GENERATE_API_BASELINE=1 dotnet test tests/MiniArch.Tests -c Release --filter "FullyQualifiedName~PublicApiSentinel"
cp tests/MiniArch.Tests/bin/Release/net8.0/PublicApiBaseline.txt tests/MiniArch.Tests/PublicApiBaseline.txt
```

  设置了 `GENERATE_API_BASELINE` 时测试把当前 API 面写到测试输出目录并直接通过；复制后审 diff，与 API 变更同一提交，并在 `CHANGELOG.md` 写 Breaking。生成器写出的文件**没有结尾换行**，不要手工补。

## 决策

- 每个核心概念一个测试文件（2026-11-30 watch 测试按此合并为每种 watch 一个文件）
- MiniArch.Tests 只引用 `src/MiniArch`：测 tooling 的东西放在 tooling 自己的项目里，库测试不为 runner 背依赖
- 集成测试只保留一条完整路径，且只用公共 API
- 结构变化测试必须保留 `Set` 的 in-place 语义断言
- command buffer 测试需要锁定 recording 不提前发布 layout 变化
- query 并发测试必须覆盖热缓存和冷首次 materialize 两类场景
- 零分配测试的 warmup 必须循环 ≥10 次（避免 Tier 1 升级的假分配）
- 不用反射钉私有字段名：改名后"字段不存在"断言会空过，"字段存在"断言会无意义地失败；要守的行为用行为测试守
- 发布审计运行 `dotnet list miniArch.sln package --vulnerable --include-transitive`；测试工程使用 xunit 2.9.3+，避免旧 xunit 经 `NETStandard.Library 1.6.1` 带入已公告的 `System.Net.Http` / `System.Text.RegularExpressions 4.3.0`

## 认知模型

- 运行时行为的安全网；API 面与 v5 字节各有一个金标准哨兵

## 入口

- 第一次读：`IntegrationTests.cs` → `CommandStreamTests.cs` → `WorldStructuralChangeTests.cs`
- 修 bug：对应功能的测试文件；回归索引见 `kb-code-review-findings.md`
- 运行测试：`tools/scripts/test.ps1` 或 `dotnet test`（性能相关一律 `-c Release`）
- 构建（含 sln 成员检查）：`tools/scripts/build.ps1 -Configuration Release`
- 依赖漏洞：`dotnet list miniArch.sln package --vulnerable --include-transitive`
- 运行 benchmark：`tools/scripts/benchmark.ps1`（默认注入 `--filter *`，走 BenchmarkDotNet switcher；`MiniArch.Benchmarks` 的 `command-buffer` 分派需要 `args[0] == "command-buffer"`，要跑它请直接 `dotnet run -c Release --project tests/MiniArch.Benchmarks -- command-buffer [--full]`）。模式清单见 `kb-perf-harnesses.md`

## 坑点

- 只跑局部测试不看整体迁移可能破坏；跑完 `CommandStreamTests` 还必须回归 lifecycle / structural-change / query
- `Remove` 只快不一定是好事——需确认 archetype 在复用已有空 chunk
- `Create` 只看时间不看 entity metadata 扩容分配可能漏掉问题
- `MiniArch.Benchmarks` 侧：混合 benchmark 必须用固定种子保证 MiniArch 和 Arch 输入一致；complex query benchmark 如果从空实体逐组件 `Add` 到终态，会残留大量空 archetype；snapshot benchmark 不能把 world 构建或 byte[] 预生成算进 save/load 时间；warmed query benchmark 需要 setup 阶段先 materialize 匹配 archetype
- `FrameDelta` 跨 world replay 要求双方从同一初始态按相同 frame 顺序推进
- 测试名要稳定，方便 agent 用 `--filter` 定位；改名时同步 `kb-code-review-findings.md` 的索引
- 无限循环/死锁 witness 若用 `Task.Run + Wait(timeout)`，在 solution 多 testhost 并行占满 ThreadPool 时会误报；使用 `TaskCreationOptions.LongRunning` 的独立线程执行被测操作，timeout 只裁决真实无进展
- 2026-11-30 删除的 API 的测试已删除或改写：`CreateMany*`、混用 entity-id 模式的三个 BUG 测试、`FromWire_*`（改名 `Deserialize_*`，测试侧用 `TestDelta.FromWire` / `FrameDeltaTestExtensions`）、`TrySetBit_*`（改名 `MaskBuilder_TrySet_*`）、`Destroy_with_huge_entity_id_does_not_oom_in_prescan`（改名 `Replay_destroy_with_huge_entity_id_is_a_noop`）、`BUG_Replay_existing_reservation_does_not_double_count_reserved_entity`（反转为 `Contract_real_id_self_replay_is_rejected_before_any_mutation`）、`QueryDescription_RequiredTypes_is_defensive_snapshot`、`Query_can_order_entities_with_component_comparer`、`UnsafeGetComponentSpanAt_*`（改为 `TryGetSpan_*`）、`CopyColumnsFrom_*`（改为 `CopyRowsFrom_*`）、平坦实体缓存的 generation/一致性测试。新测试不要再写 producer 自我 Replay real-id delta 的流程，用 `Submit` 或 Replay 进 `WorldClone`
- 构造 CommandStream 用 `new CommandStream(world, deferredEntities: true)`；对象初始化器 `{ DeferredEntities = ... }` 已不能编译。构造 World 的命名参数是 `initialArchetypeCapacity`（`chunkCapacity:` 已不能编译）
- 只有 Debug 编译的测试（`#if DEBUG` 断言类）会让 Debug 的测试总数多于 Release；反过来 `#if !DEBUG` 的测试（如 `GetSpan` 的 Release 失败方式）只在 Release 跑
- **span 批量删除测试必须传 > 8 个 handle**：`World.Destroy(ReadOnlySpan<Entity>)` 对长度 ≤ `World.SmallDestroyThreshold`（8）的输入走逐个 `Destroy`，collect/group/`CompactRemoveRows` 一行都不执行。想测 batch 路径就断言 `handles.Length > World.SmallDestroyThreshold`；想测 dense（hole-fill）而非 sparse，还要让删除数 × 5 ≥ 原型行数（参照 `ChunkedRowMoveTests.Dense_multi_segment_batch_destroy_fills_chunk0_holes_from_the_last_chunk`）。2026-11-30 最终审阅发现 `WorldLifecycleTests.DestroyMany_multi_segment_partial_archetype_matches_loop_checksum` 只传 5 个 handle，曾被知识库当作 chunked batch 路径的证据，实际从未进入该路径
