---
title: Architecture Mechanistic Review
module: MiniArch.Core
description: Mechanistic insight of the entire miniArch ECS library — one-line truths, subsystem breakdown, data flows, known issues, and design tensions. Links to per-subsystem kb pages for depth.
updated: 2026-12-13
---
# Architecture Mechanistic Review

> 这个页面只做**整体审视**：每个子系统一句话真相 + 真实问题 + 设计张力。
> 深度实现细节在各 `kb-*.md` 子模块页里，**不在这里重复**。

## 这个模块是干什么的

- 整体架构审视记录：把 miniArch 拆成"哪些子系统、各自一句话在做什么、彼此怎么连接"
- 标注当前已知问题和可疑取舍，作为改动决策的入口
- 不替代各 `kb-*.md` 页的详细实现记录——单一事实来源在那里

## 认知模型

miniArch = 一张 entity→location 表 + 按组件集合分组的**可增长**密集 byte 存储 + 一套延迟命令录制器。
所有功能都是这三个原语的组合。

## 架构

```
ComponentRegistry.Shared (进程内全局 Type↔id)
  ↓
ComponentType (internal int wrapper) → Signature (排序 ComponentType[] + ComponentMask 512-bit)
  ↓
Archetype (单块 byte[] 或多 Segment，按列排布所有组件数据)
  ├── 内联 edge cache: _addDestinationCache / _removeDestinationCache (Archetype?[] 直索引)
  └── ChunkView (public readonly struct 视图，屏蔽单块/多 Segment 差异)
  ↓
QueryCache (archetype/chunk 快照 + 两段式失效: archetypeCount + per-archetype ChunkCount)
  ↓
World (拆分为 5 个 partial 文件，三层 archetype 查找，编排一切)
  ↓
CommandStream (typed store 录制器) → FrameDelta (packed byte[] + varint op 流) → CommandStream.Replay → World.ReplayCore (internal)
WorldSnapshot / WorldClone / WorldStateSnapshot (持久化 + 内存快照)
```

## 核心子系统

### 1. 实体身份 (Entity / Version / FreeList)
- `Entity = (id, version)` 二元组；World 维护 `_records: EntityRecord[]`（唯一 version 权威）与 `_freeIds: int[]`（有序 LIFO id 栈）。不再存冗余 `RecycledEntity`/`FreeEntityEntry` version。
- 分配：free-list pop 后从对应 record 读 version，或 `_entitySlotCount++`；销毁：`record.Version++` + 清空 location + free-list push id。LIFO 顺序不能由 records 推导；`RepushFreeEntry(expectedVersion)` 先核 record 的当前代际再保序移动，stale 取消不得扰动新代 id。
- 分配器操作只有一个 owner，且全部在单一写线程上运行（World 无内部同步）：`AcquireEntityId`（Create 路径）、`ReserveEntity`（CommandStream 预留与 placeholder Replay）、`KillEntityRecord(s)`、`TryReleaseReserved`、`RepushFreeEntry`、`TryRemoveFromFreeList`；这些分配器操作只经 `EnsureFreeIdCapacity` 增长 free-list；Load/Clone 的 snapshot bridge（`InitializeSnapshotSlots`、`SetSnapshotFreeList`）在新建 World 上自行 `Array.Resize` `_freeIds`。带锁的 `ReserveDeferredEntity` 与 `_entityIdLock` 于 2026-11-30 删除（无生产调用者）
- liveness 只有一个谓词 `TryGetLocation`；需要抛错的入口经 `RequireLocation` → 冷路径 `ThrowNotAlive`（从未创建 / slot 空 / 版本已更新三分诊断）
- 代码位置：`World.EntityLifecycle.cs`

### 2. 存储 (Archetype)
- 按列排布所有组件数据，swap-remove 删除行
- 读取/写入：`Unsafe.As<byte, T>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_data), columnOffset + row * elementSize))`
- `_componentIdToColumnIndex: int[]`：component id → 列索引 direct map
- **双存储模式**（详见 `kb-chunk-storage.md`）：
  - 非 chunked：单 `_data: byte[]` + `_entities: Entity[]`，容量恒 ≤ 一段（ctor 夹取）；翻倍目标 `max(required, 2·cap)` 超过一段即晋升（2026-11-30），因此非空 chunk 行数序列只取决于当前行数（`EntityCount`）与段容量（`GetChunkRowCount = clamp(_count − i·segCap, 0, segCap)`）；只有 `ChunkCount`（空尾段个数）取决于峰值/历史
  - chunked：`Segment[] _segments`，每 segment 固定容量（目标 ~2 MB/segment），单向晋升不回退
  - `IsChunked` 是派生属性：`=> _segments is not null`（不再存 `_isChunked` 字段）
  - `AddEntity = AllocateRows(1) + WriteEntityAt`：分配/写入分离，消除 `EnsureCapacity` 切换模式导致的二次检测 bug 类
  - **一种 chunk 表示**（2026-11-30）：flat 数组就是 chunk 0，全局行 `r` 在两种模式下都在 chunk `r >> shift`；`ChunkCount`/`GetChunk*` 让读路径与冷路径不分模式，只有 `RemoveAt` 与单 cell 访问这类热路径保留 `IsChunked` 分支
  - `PromoteToChunked` 零拷贝晋升：flat 先长到恰好一段，再直接成为 segment 0（推翻旧"统一拷贝路径"），其余段由 `GrowChunked(required - Capacity)` 追加
  - 冷路径按存储块写一次：`CopyRows`（chunk / packed backup 之间）、`CopyRowsFrom`（Clone）、`CopyRow`（compact 与单实体 Clone）；chunked 平坦实体缓存已删除，读者按 chunk 读
- `ChunkView`（public readonly struct）对用户屏蔽底层模式差异，`ForEachChunkParallel` 也透明
- 代码位置：`Archetype.cs`（字段/metadata）+ `Archetype.Storage.cs`（存储操作）+ `Archetype.TestHooks.cs`（`*ForTesting` 内部方法，与生产职责分离）
### 3. Archetype lookup（三层）

| Lookup | 触发场景 | 复杂度 |
|---|---|---|
| `_archetypes: Dict<Signature, Archetype>` | 创建 archetype 主路径 | O(1) 哈希 |
| `_archetypeByMask: Dict<ComponentMask, Archetype>` | Replay 路径零分配查找（仅 cache canonical mask） | O(1) 哈希 |
| `_archetypeByHash: Dict<int, List<Archetype>>` | 非 canonical mask 哈希旁路（组件 id ≥ 512） | O(1) + 桶内线性扫描 |

`_archetypeByMask` 只 cache "canonical" mask（popcount == component count，即所有 id < 512）。高 id archetype 故意不进 mask cache，避免不同 signature 在 mask 上碰撞。`IsMaskCanonical`（`World.cs:522`）做这个不变式检查。对于非 canonical mask（含 id ≥ 512 的组件），`_archetypeByHash` 提供基于 hash 的旁路查找，避免每次分配 Signature 对象。

> **历史**：曾存在第三层 `TryGetArchetype(types)` 线性扫描 fallback，用于兼容 CommandStream 早期版本未排序的 signature。CommandStream materialize 改为显式排序后该 fallback 变死代码，已于 2026-06-29 删除。

### 4. Signature & ComponentMask
- Signature：不可变排序 `ComponentType[]` + 缓存的 hash + 缓存的 512-bit mask
- `CreateNormalized` escape hatch：跳过排序/拷贝，直接持有调用方传入的数组——前置条件严苛，文档明示
- ComponentMask：8 × ulong（id 0..511），手写 8-way 分支 JIT 友好；`MaskBuilder` 是 mutable counterpart（只有 `SetBit`；`TrySet` 于 2026-12-05 随调用方消失删除）；canonical 判定由 `World.IsMaskCanonical(mask, count)` 用 popcount 完成（`BitsSet` 已于 2026-11-30 删除）
- Edge Cache：内联在 Archetype 上的 `Archetype?[] _addDestinationCache` / `_removeDestinationCache`，按 componentId 直索引

### 4b. 回滚快照池（2026-07-25 generation lease）
- `World._stateSnapshotPool: Stack<WorldStateSnapshotPayload>` 只复用大数组 payload；公开 `WorldStateSnapshot` 是 readonly value lease（payload 引用 + capture generation）。
- `CaptureState()`：无 real-id reservation 时 Pop/创建 payload，递增 generation 并填充，返回零分配 value lease；payload 的 free-list 也是有序 `int[]`，version 从 record 表唯一推导。
- `RestoreState(lease)`：校验 live/generation/source World；恢复后回收 payload。旧 lease 即使 payload 被再次 Capture 也保持失效。
- 未 Restore 的 checkpoint 由 `lease.Dispose()` 显式淘汰并回收 payload；滚动 ring 覆盖 slot 前必须 Dispose。
- 池容量自我稳定在峰值并发使用量 → GGPO 多帧窗口（N 帧预测+乱序 restore/淘汰）稳态零 GC。
- value lease 同时解决两类失败：double-restore，以及 class payload 复用后旧引用“复活”并消费新 snapshot 的 ABA；只在复用 class 内加字段无法区分别名。
- 详细契约与测试索引以 `kb-snapshot-persistence.md` 为单一事实来源。

### 5. 组件类型系统
- `ComponentType` = `internal readonly record struct` 包 int；用户侧只见 `<T>` 泛型
- `ComponentRegistry.Shared` 全局 copy-on-write
- `Component<T>.ComponentType` 静态字段消除热路径查找
- **跨进程约束**：`ComponentType.Value` 是进程内 int，FrameDelta wire 直接 varint 编码——跨进程使用必须双方 `ComponentRegistry` 注册顺序一致（见 `FrameDelta.AsSpan` XML doc）

### 6. Query 系统
- World 用唯一的 `Dictionary<QueryDescription, QueryCache>` 复用查询；miss 时才将 `Type` 集合编译为 `QueryFilter`，由 `QueryCache` 保存匹配数据及 archetype/chunk view 结果。发布与失效细节见 `kb-query-invalidation.md`。
- **两段式失效**（`Core/QueryCache.cs` `EnsureRefreshed`）：
  - 快路径：`World.ArchetypeCount == _lastArchetypeCount` → 不扫
  - 慢路径 A：archetype 数量变 → `Refresh` / `RebuildCache`（全量匹配；World 的有序 archetype snapshot 会在中间插入，不能只扫尾部）
  - 慢路径 B：matched archetype 的 `ChunkCount` 变（chunked 追加段）→ `RefreshViewsOnly`（不重做 match，只重建 ChunkView）；晋升不改变 `ChunkCount`，flat view 指向的 chunk 0 晋升后仍有效
- `Matches`：mask 预过滤 + `Signature.Contains` fallback for id ≥ 512
- 用户层 `MiniArch.Query` 是 struct facade：`GetChunks()` 零拷贝、`ForEachChunk` / `ForEachChunkParallel`；`OrderByComponent<T>` 每次枚举从 `ArrayPool` 租 `(值, Entity)` 缓冲，相等键按 `Entity.Id` 排；`OrderByEntityId` 不用池，而是在 `QueryCache` 上缓存排好的数组，以长度 + 按 chunk 算的 fingerprint 校验（未命中分配新数组）
- 两类 chunk 迭代入口：
  - `ForEachChunk(ChunkAction)` / `ForEachChunkParallel(ChunkAction)`：基于 delegate，缓存 delegate 时零分配
-   `ForEachChunk<TForEach>(ref TForEach)` / `ForEachChunkParallel<TForEach>(TForEach)`：基于 `IChunkForEach` struct 接口（`Query.cs:226`），JIT 特化去虚化、零分配。`ref` 路径支持 stateful accumulator；by-value 路径供并行 worker 拷贝（不能用 `in` 因 Parallel.For lambda 不允许捕获 ref-like 参数）
- `ForEachChunkParallel` 总是按行分区（2026-11-30）：粒度 `ceil(rows / ProcessorCount)`，片段不跨 chunk，空 chunk 不回调；分区写进按调用线程 + job 类型租用的状态自有 buffer，稳态零分配（详见 `kb-parallel-query.md`）
- 代码位置：`Core/QueryCache.cs`（`QueryCache` internal class）+ `Query.cs`（`MiniArch.Query` facade + `IChunkForEach`）+ `World.QueryCache.cs`

### 7. 扁平实体（原 Hierarchy 已移除）
- `World` 不再持有关系表；销毁、单实体克隆不遍历实体关系。普通组件 `Entity` 引用仍是数据，不是内置所有权。
- 旧文件/旧 delta 的拒绝与迁移边界见 `kb-hierarchy-runtime.md`，本页不重复协议细节。

### 8. CommandStream（recorder 层）
- 唯一 public recorder 是 `public sealed partial CommandStream`：record 与 consume API 由同一个 owner 管理，所有 mutator 直接调用且无锁
- per-component-type typed store（`ComponentStore<T>`：main `StoreEntry<T>[]`）append-only 录制
- created entity 持有连续的 `ComponentSlice` 区间，录制时折叠每类最终值；物化按插入序匹配计划，写出仅在乱序时复制排序。已有实体通常在 Submit 应用时直接判活；需预先过滤的边界见 `kb-command-stream.md`。
- `Submit()` 直接写 typed value 到 World（零序列化）；`Snapshot()`/`SnapshotInto()` 编译成 `FrameDelta`；权威 host 转发给 mirror 时先 `SnapshotInto(delta)` 再 `Submit()`。帧状态直接是 `CommandStream` 字段（2026-11-30 删除 `SubmitAndSnapshotAsync`/`IntoAsync` 及 `FrozenState` 双缓冲，见 `kb-command-stream.md`）
- entity-id 模式是构造参数 `CommandStream(World, bool deferredEntities = false)`，生命周期内固定：`false` 时 `Create()` 立即分配 real id；`true` 返回 placeholder（多 host lockstep）。只有一种创建方式（`Create` + `Add`；`CreateMany` 于 2026-11-30 删除）
- real-id delta 不能 Replay 回其 producer World（reservation 仍被持有，mutation 前拒绝）；producer 用 Submit 应用自己的帧
- `CommandStream` 不支持并发调用；Query 的并行只读迭代是正交能力
- 历史：per-entity 去重的 `CommandBuffer` 于 2026-06-26 YAGNI 删除；并行 recorder 及只为共享两种策略存在的 public base 于 2026-08-29 删除

### 9. FrameDelta（wire format 层）
- 单一 `byte[] _buffer` + 时序排列的 op：`[1B tag][varint entityId][varint version][payload...]`
- 非层级 opcode 的既有数值/格式保持；旧 `0x04`/`0x05` 关系操作明确拒绝，不重编号、不当 no-op（迁移边界见 `kb-hierarchy-runtime.md`）
- Varint codec显式拒绝 5 字节 / 32 位溢出
- `AsSpan()` 直接 `new(_buffer, 0, _length)` —— 零拷贝网络发送
- `Deserialize(wire)` 是唯一的 wire→delta 入口：实例方法复用 `_buffer`，容量足时零 GC 分配（静态 `FromWire` 于 2026-11-30 删除，现为测试 helper）；操作数是 `OperationCount`（原 `DeltaCount`）
- `EnsureCapacity`（snapshot 预分配）与写入期 `Grow` 共用一个至少翻倍的 `Reallocate`，复用 target 的增长是几何级的
- 两种 entity-id 模式（placeholder vs real），wire format 相同，由 CommandStream 的构造参数 `deferredEntities` 决定 producer 行为

### 10. World（编排者）
- 拆分为 5 个 partial 文件：
  - `World.cs`：字段 + TryGet/Get/Has + Clone + Replay + archetype lookup + Checksum/CanonicalChecksum（唯一公开 checksum 入口）/CaptureState/RestoreState + snapshot bridge methods（`InitializeSnapshotSlots`、`SetSnapshotEntityVersion`/`SetSnapshotLocation`/`SetSnapshotFreeList`、`FreeList`、`RecalculateReservedCount`、`ValidateSnapshotEntitySlot`；`CopyFreeIdsFrom` 已删，Clone 用 `SetSnapshotFreeList(source.FreeList)`）
  - `World.EntityLifecycle.cs`：Create/Destroy + free list + 版本管理
  - `World.Create.cs`：手工维护的泛型 Create 重载 + 每 World archetype 缓存
  - `World.QueryCache.cs`：Query 缓存管理 + `GetSingleton<T>`
  - `World.StructuralChange.cs`：Add/Set/Remove（当前语义：`Add` strict throw，`Set` 缺失时抛异常，`Remove` 缺失时 no-op；详见 `kb-design-rationale.md` §2.9）
- 结构变更核心：查 `EntityRecord` → 算目标签名 → edge cache（命中内联，未命中走 NoInlining 创建并 `CacheEdge` 双向写入）→ 唯一的 AggressiveInlining `MoveEntity(entity, sourceInfo, destination)`。2026-11-30 删除了不可达的 try/catch 回滚（异常区阻止内联），合并 `MoveEntityCore`/`FinishMoveEntity`/`MoveEntityFromBytes`

### 已删除的子系统
- **CommandBuffer**（2026-06-26）：per-entity 去重的录制器，被 CommandStream 取代。详见 `kb-command-stream.md` 的历史段落
- **DebugMetrics**（2026-06-08）：整个子系统 YAGNI 删除。删除内容：`WorldDebugMetrics` / `CommandBufferDebugMetrics` struct、`#if DEBUG` 计数器累加、`GetDebugMetrics()`/`GetDebugReport()` API、`DebugMetricsTests.cs`。替代方案：`dotnet-trace` / `EventSource` 外部采样，或 benchmark 中 `PERF_DIAG` 条件编译临时埋点

## 已知问题

> **已评估的"问题"入口**：大部分条目已被 `kb-design-rationale.md` 详细评估过，此处只保留结论和交叉引用。

### P2. Edge Cache 直索引稀疏膨胀
- `_addDestinationCache` / `_removeDestinationCache` 用 `Archetype?[]` 按 componentId 直索引
- component id 稀疏（如 max=10000 但只有 2 个组件）时数组浪费内存
- 当前游戏场景下 component id 密集，trade-off 合理

### P4. 原 Hierarchy side-table 表达力缺失 — 能力已退役
- 这是删除前的历史设计张力，不是当前待修问题；扁平化的理由见 `kb-design-rationale.md` §2.4/§3.4，当前边界见 `kb-hierarchy-runtime.md`。

### --- 以下为已评估并解决或拒绝的条目 ---

### P1. Query 失效粒度 — 已评估，不值得改
- 稳态 = 一次 `cmp`（`archetypeCount == _lastCount`），已是最优
- 非稳态 refresh 成本（~250ns）比 archetype 创建（~5000ns）小两个数量级
- Per-filter 跟踪用代码复杂度换噪音级 CPU 时间
- 详见 `kb-design-rationale.md` §2.8 及 §3.1

### P3. Add/Set/Remove 语义 — strict Add（已校准）
- `Add<T>` strict throw（已存在时抛异常）；`Set<T>` strict throw（不存在时抛异常）；`Remove<T>` 缺失时 no-op
- B1/B4（Clone 后同帧重复 Add）已通过 CommandStream 的 batch dedup 在 materialize 前去重解决，不再需要 World.Add 覆盖
- `TryGetComponentIndex` 是语义分支本身——Add 必须先判断存在性，不是多余防御
- 详见 `kb-core-ecs.md` 决策段 + `kb-design-rationale.md` §2.9

### P3b. CaptureState/RestoreState — 已修复
- 2026-07-25 改为 pooled payload + generation-stamped readonly value lease；同时保证 stale handle fail-fast 与稳态零 GC

### P5. free-list：普通栈顶 O(1)，real-id 集中取消可能二次退化
- `AlignCancelledBatchFreeListOrder` 和 `EnsureReplayReservation` 都可能反复执行中段保序移除；不要用反向 HashSet 给普通分配增加维护成本。
- 2026-12-13 前缀/后缀取消同工作量对照及语义约束见 `kb-design-rationale.md` §3.6。

## 决策

### 边界收紧与机制减法（2026-10-12）

结论：减少同一状态的重复保存，不把不同观察合同硬并成一条通用路径。用户本轮只批准第 1 项；第 2、3 项保留为讨论记录，未实施、也不进入本轮计划。

1. **已实施：World 的 Query 缓存由两张表减为一张。** `GetAdvancedQuery`（2026-11-30 改名 `GetOrCreateQueryCache`）直接按描述复用 QueryCache；删除中间 filter 字典、一套 COW 发布循环和无 caller 的 filter 键等值/哈希成员。Filter 仍作为匹配数据存在，公共 API、两段失效与结果顺序不变；World 清理与 fresh-world slot guard 改查剩余缓存。并发等价描述共享和 query-only World 初始化拒绝已有合同测试，详细 owner/验证入口以 `kb-query-invalidation.md` 为准。
2. **未选，本轮不做：为 Load 增加调用方字节预算。** `WorldSnapshot.Load(Stream)` 在解析前读到 EOF；风险单一入口见 `kb-code-review-findings.md` 的当前未修风险。候选为带 `maxBytes` 的重载，在复制阶段对 seekable/non-seekable 流执行同一预算，再复用原 CRC、dry validation 和 construction；预算含 header 与 CRC，不改 v5 格式。不凭空定 256/512 MiB 默认 cap，不改流式解析器。保留旧重载就仍保留无实用预算的入口，不能宣称风险已全局关闭；输入字节预算也不等于峰值 RAM 保证。验证边界：合法长度恰好成功、少 1 字节拒绝、非 seekable 超限停止、调用方 stream 不被关闭，以及既有往返/CRC 回归。
3. **（2026-11-30 已以更强形式实施：模式改为构造参数，见 `kb-command-stream.md`；以下为当时的讨论记录）未选，且需单独批准破坏性合同：CommandStream 一帧内模式不变。** 当时 `DeferredEntities` 是自由 setter；仓内非初始化赋值只见于测试，但 true→false 后输出 real-id Snapshot 已有回归，不能当死路径删除。候选只允许空帧选模式，非空帧拒绝实际值变更；复用 `_frameTimeline`，不新增 mode 类型。这样可去掉 deferred Snapshot 的 immediate-batch 混用扫描，以及 real-id Snapshot 为帧中切换执行的 placeholder 转换；`ResolveDeferredCreates` 还清理旧 replay tracking，不能机械删掉此责任。两种 Create/输出语义及 async 始终 real-id 仍保留；取消 placeholder 的 emit 过滤不能删除。验证需覆盖双向拒绝、空帧/Clear 后允许、取消的 allocator parity、own/peer slot 解析与 async real-id 输出。外部调用未知，适合作为下一主版本候选，不作为 7.2 补丁。

第 1 项验收包括等价/并发/热路零分配/fresh-world guard 的定向回归，以及 Release build/test、Hero baseline gate 与适用 soak。门禁只约束回退，不把删除一层查表宣称为已测得的吞吐提升。

**不列为架构优先项的小清理**（2026-11-30 均已完成）：`WorldClone` 改用 `SetSnapshotFreeList(source.FreeList)`，删除 `CopyFreeIdsFrom`；`FrameLookup` 的 `_capacity` / `_rowCapacity` 删除，改由 `_keys.Length` / `_flatRows.Length` 推导（key/row 两个容量维度仍分开）。

**本轮明确不做**：
- 不把 typed Submit 改成 serialize + Replay；已有双路径的理由见 `kb-command-stream.md`。
- 不合并 Save/Load、独立 Clone、同 World rollback lease，也不合并两种 checksum 投影；观察域见 `kb-snapshot-persistence.md`。
- 不把 `Snapshot → Clear → Replay` 仅换成新参数/别名：那只是把 `_pendingReplay` 转嫁给调用方，未消除 slot 保存/解析责任。实际解析依据是显式 `resolveSlots` 与 stream 的注册状态；Snapshot XML 的旧 local-object marker 描述不能作为合同依据，见 `EntitySlotTests.Track_Replay_deserialized_delta_resolves_with_explicit_flag`。
- 不删除 Query 的两段失效、borrow 边界或 Watch 的 pull baseline。

### 已评估的历史性能提案

**O1-O5 已全部处理或拒绝**：
- O1（Query 增量失效）、O3（swap-remove 大组件）、O5（free-list 反向索引）→ 已评估，不值得做（见 `kb-design-rationale.md` §3）
- O2（Signature 分配）→ 已有每 World Create archetype 缓存 + edge cache 解决（见 `kb-design-rationale.md` §3.7）
- O4（FrozenState 字段对调）→ 历史：曾改为 `FrozenState` 引用对象整体换出/回收；2026-11-30 `FrozenState` 随 async API 一并删除，帧状态直接是 `CommandStream` 字段，提案不再适用

没有证据要求重开整套架构。当前风险与已验证安全猜想统一记录在 `kb-code-review-findings.md`；上述候选按边界分别验证，不打包成通用框架重写。

## 设计张力

| 张力 | 选择 | 原因 |
|---|---|---|
| 全局 Registry vs World 隔离 | 全局 | 真实游戏场景正确；省一层间接 |
| 单线程写入 vs 并行读取 | 单线程写 | archetype ECS 经典约束 |
| 内置层级 vs 扁平实体 | 扁平实体 | 不承载通用父子关系；迁移见 `kb-hierarchy-runtime.md` |
| 大文件 vs partial 拆分 | partial 5 文件 | 按职责分组，保持编译单元聚焦 |
| 直索引 edge cache vs bounded cache | 直索引 `Archetype?[]` | O(1) 查找，简单可靠；稀疏 id 场景的代价已被承认 |
| CommandBuffer per-entity 去重 vs CommandStream typed store | CommandStream（独存） | 实测更快，去重语义无真实消费者，YAGNI |
| FrameDelta IR 折叠 vs 原样时序 op 序列 | 不折叠 | 折叠状态机的复杂度转嫁到跨帧 id 回收 bug 上得不偿失。多帧按顺序逐帧 Replay；曾有的字节拼接 `Concat` API 早已删除 |
| Submit 直接 Apply vs 统一走 Replay | 双路径 | Submit 是本地 canonical 路径无 Replay 不变式；详见 `kb-command-stream.md` |
| `WithTag<T>()` vs `With<T>()` 标签查询 | `With<T>()`（独存） | MiniArch 没有独立标签概念，零大小组件就是标签，`With<T>()` 可查询。`WithTag<T>()` 是纯冗余 API 面，YAGNI 拒绝（详见 `kb-glossary.md` "Tag" 条目） |

## 做得好的地方

- **两层 archetype lookup**：Signature dict（权威）+ Mask dict（canonical-only，零分配 Replay 路径），每层职责单一
- **两段式 query 失效**：archetypeCount 粗扫 + per-archetype `ChunkCount` 细扫
- **CommandStream typed store**：替代旧 entry stream 后反超 Friflo，详见 `kb-command-stream.md` vs Friflo 段
- **FrameDelta packed byte format**：单一 buffer + varint + tag，零拷贝网络发送
- **唯一的 `MoveEntity`**：无异常区、可内联，Add/Remove/raw Add 共用；`RemoveAt(row, records)` 自己修正被移动 record，调用方不再各自修正
- **`[SkipLocalsInit]` / `AggressiveInlining` / `Unsafe.As<byte,T>`** 系统化性能卫生
- **Add/Set alias 文档化**、`Unsafe`/`Try` 前缀一致——命名诚实贯穿全库

## 入口

- 第一次理解整体：本文档 → 各 `kb-*.md`（按 `INDEX.md` 路标）
- 改存储：`kb-chunk-storage.md` + `Archetype.cs` / `Archetype.Storage.cs`
- 改录制/同步：`kb-command-stream.md` + `CommandStream.cs` / `FrameDelta.cs`
- 改 query：`kb-query-invalidation.md` + `kb-parallel-query.md` + `Core/QueryCache.cs`
- 迁移旧 hierarchy 调用方/数据：`kb-hierarchy-runtime.md`（不再有 runtime `HierarchyTable`）
- 改持久化：`kb-snapshot-persistence.md` + `WorldSnapshot.cs`

## 坑点

- 见各子模块 kb 的"坑点"段；本文档不重复
- **整体最大的坑**：曾经存在的 kb 文档落后于代码演进（如本页历史版本描述已删除的 CommandBuffer），改动前如果只读 kb 会被误导——**必要时直接看代码**
