---
title: MiniArch Core ECS
module: MiniArch.Core
description: Target ECS architecture for entities, archetypes, flat byte chunk storage, direct-index writes, signatures, and queries
updated: 2026-12-13
---
# MiniArch Core ECS

## 这个模块是干什么的

- 创建、销毁和迁移实体
- 管理 entity metadata 容量和批量创建
- 给 CommandStream 提供 deferred entity reservation、structural mutation 和 batch replay 挂接点
- 维护签名到 archetype 的映射，用 chunk 做 dense SoA 存储
- 让 `Set` 走 typed-column / direct-index 的原地写入路径
- 让 query 先按 archetype 过滤，再按 chunk 迭代

## 架构

- 核心组成（文件拆分为 partial 类）：
   - **World partial 文件族（5 个）**：详见 `kb-architecture-review.md` §10
  - **Archetype partial 文件族（3 个）**：
    - `Archetype.cs`：字段声明、构造函数（容量夹到一段、`ComputeElementSizes` 一次性校验组件类型）、metadata 属性（EntityCount/Capacity/ComponentTypes）、edge cache（`CacheEdge` 一次写 add/remove 双向）、component index resolution
    - `Archetype.Storage.cs`：存储操作（chunk 访问 `ChunkCount`/`GetChunk*`、EnsureCapacity、GrowFlat、`PromoteToChunked`（零拷贝）、GrowChunked、AddEntity、AllocateRows、WriteEntityAt、`RemoveAt(row, records)`、`CompactRemoveRows`、component read/write、`CopyRowsAcrossEdge`、`CopyRows`/`CopyRowsFrom`/`CopyRow`、packed backup、CopySmall）
    - `Archetype.TestHooks.cs`：`*ForTesting` 内部方法（ForceChunked、AddSegment），与生产职责分离
  - `ChunkView.cs`：**public** readonly struct，一个 chunk 的视图（flat 原型是 chunk 0；给用户 batch API 用）
  - `Signature.cs`：组件集合键（排序 `ComponentType[]` + `ComponentMask` 512-bit bitmask）；不实现 `IEnumerable`，遍历用 `AsSpan()`
  - `ComponentMask.cs`：512-bit bitmask（8 × `ulong`），加速 signature 匹配；`MaskBuilder` 增量构造 mask（`SetBit` 对 id ≥ 512 不置位）；`World.GetOrCreateArchetype(mask, types)` 的两个调用方（Submit 物化计划重建、Replay Create 原型查找）在填类型的同一循环里建 mask。2026-12-05 试过让它内部用 `Signature.ComputeMask` 推算（调用方只传类型），全未命中的 createrr 场景 Submit +5%、Replay +3%，已还原
   - `QueryFilter.cs`：query filter 的内部执行形状
  - `QueryComponentSet.cs`：排序组件集合（仅 `CreateFrom` 批量入口；不实现相等比较，2026-11-30 删除）
  - `QueryDescription.cs`：可跨 world 复用的 query 描述，保存 world-agnostic 的 `Type` 集合（只经 internal span 访问器读出；公开的 `RequiredTypes`/`ExcludedTypes`/`AnyTypes` 已删除，`IsExact` 改 internal）
  - `ArrayGrowth.cs`：追加型缓冲的唯一增长策略（`EnsureLength`/`NextLength`：至少翻倍、不低于最小长度、上限 `Array.MaxLength`），见下方决策
   - `Query.cs`：`MiniArch.Query` 用户面 struct facade，包装 `Core.QueryCache` 提供 `GetChunks()` / `ForEachChunk` 等迭代入口
   - `Core/QueryCache.cs`：`internal sealed class`，负责 archetype 过滤和 chunk 快照缓存、两段式失效
  - `ComponentRegistry.cs`：全局 `Type ↔ ComponentType` 双向映射（copy-on-write）；`GetFingerprint()` 算 SHA-256 指纹供跨进程握手
  - `ComponentSchema.cs`：**public** 静态门面，`Fingerprint()` 返回注册表 SHA-256 指纹——调试期版本兼容性校验工具
  - `ComponentType.cs`：`int` wrapper
  - `ComponentSizeCache.cs`：`Type → size` 缓存
  - `Entity.cs`：`(id, version)` 二元组
  - `EntityRecord.cs`：`(Archetype, RowIndex, Version)` 16 字节，合并版本与位置
  - `EntityAccessor.cs`：ref struct，一次 entity 定位后直读/直写多个组件（跳过重复的 `_records` 查找）；`Get<T>()` 返回可写 `ref`，写入用 `accessor.Get<T>() = value`（`Set<T>` 已于 2026-11-30 删除）
  - `ArchetypeStats.cs`：`ArchetypeStats`（单 archetype 快照），纯按需推算、零新增状态。`WorldStats` / `World.GetStats()` 已于 2026-11-30 删除，全局数字直接读 `World.EntityCount` / `EntityCapacity` / `GetArchetypeStats().Length`
   - `ComponentLayout.cs`（原 `ManagedReferenceCheck.cs`）：组件类型反射走查的单一入口——托管引用检测 `IsManaged`、任意深度 `LayoutKind.Auto` 检测 `FindAutoLayout`、实例字段与字段偏移，供存储准入、持久化 plan 与 schema import 共用

- **已删除**：
  - `DebugMetrics.cs`：整个文件已删除（YAGNI 清理），`WorldDebugMetrics`/`CommandBufferDebugMetrics` 类型已移除

- 数据流 / 控制流：
  - `CreateEmpty` 和空 reservation 物化共用每 World 的 Create 缓存 0 号槽，泛型组合从 1 起。直写 `CreateInArchetype` 在取 ID 前完成扩容，`AppendPreparedEntity` 不再重复检查容量。
  - `World.Create<T...>` 在 `World.Create.cs` 手工维护 `1..16` 个组件重载；泛型组合仅持有 static cache ID，archetype 缓存在每个 World 的数组里。各 World 预热后交替 Create 不再反复分配；`World.Reset()` 已删除（2026-10-05），Load/Clone 改为新建 World，RestoreState 保留已创建 archetype 和缓存（见 `kb-cache-optimization.md`）。
  - `World.GetSingleton<T>()` 扫描所有 archetype 返回唯一含 `T` 的实体（singleton 语义：0 或 >1 抛异常），O(archetypes) 冷路径
  - `World.EnsureCapacity` 负责提前扩好 entity metadata 存储，不预建批量销毁 scratch
  - `Add/Remove`（`World.StructuralChange.cs`）先按 componentId 直查 edge cache。命中已证明源端缺失/存在该列，可直接取列号；未命中先判重或跳过缺失 Remove，再算目标签名并缓存边。
  - `Set` 在组件已存在时直接定位到 typed column 的 row，原地写回，不触发迁移
- `EntityAccessor` 缓存 `(Archetype, RowIndex)`，后续 `Get<T>` / `Has<T>` 跳过 `_records` 查找和 version check（写入经 `Get<T>()` 返回的 ref）
- `Destroy(Entity)` 只销毁指定实体，不沿组件内的 `Entity` 引用扩展目标
- `Clone(Entity)` 只复制指定实体的组件；`World.Clone()` 仍复制整个 World
- Query 读路径使用 world 发布（volatile write）的 archetype 数组快照和 query 自身发布的 matched-archetype/chunk 数组快照（`World.QueryCache.cs`）
- **Archetype 支持单块和分段两种存储模式**（详见 `kb-chunk-storage.md`）：存储为 Archetype 直持的 `_data: byte[]`（单块）或 `_segments: Segment[]`（分段），通过 `_columnByteOffsets[column] + row * _elementSizes[column]` 定位元素
- Archetype 按需增长：flat 模式翻倍直到一段（`GrowFlat` 每列 `CopyBlockUnaligned` 整列搬移），超过一段即晋升为分段：flat 先长到恰好一段，再直接成为 segment 0，晋升本身不拷行（`EnsureCapacity` → `PromoteToChunked`，`Archetype.Storage.cs`）；flat 存储就是 chunk 0，细节与"非空 chunk 行数序列只取决于当前行数与段容量（只有空尾段个数取决于峰值）"见 `kb-chunk-storage.md`
- **World 没有任何内部同步**：`Create/Destroy`、CommandStream 的 reserve 都在单一写线程上运行。entity 分配器的操作只有一个 owner（`World.EntityLifecycle.cs`）：`ReserveEntity`（原 `ReserveDeferredEntityUnsafe`；带锁的 `ReserveDeferredEntity` 与 `_entityIdLock` 已于 2026-11-30 删除）、`AcquireEntityId`、`KillEntityRecord(s)`、`TryReleaseReserved`、`TryTakeFreeId`、`CompactFreeIds`、`RepushFreeIds`；这些分配器操作只经 `EnsureFreeIdCapacity` 增长 free-list，Load/Clone 的 snapshot bridge（`InitializeSnapshotSlots`、`SetSnapshotFreeList`）在新建 World 上自行 `Array.Resize` `_freeIds`
- **liveness 只有一个谓词**：`TryGetLocation(entity, out record)`（uint 范围检查 + unchecked `Unsafe.Add` 读 `_records`）。`IsAlive`、`Has<T>` 直接用它；`Get`/`GetRef`/`Set`/`Access`/`Destroy`/`Clone`/`Add`/`Remove` 经 `RequireLocation`，失败时走冷路径 `throw NotAlive(entity)`，三分诊断：id 从未创建 / slot 为空（已销毁或未提交的 CommandStream reservation）/ slot 已是更新的 version。`AssertAlive`、`AssertValidEntityId`、`ApplyTypedSetFast` 已删除
- `World.Destroy(ReadOnlySpan<Entity>)` 先收集与 guarded `for Destroy` 等价的显式目标（dead/stale handle skip、重复输入去重），再按 archetype 批量移除 storage。存储策略按密度 R/M 分三路：
  - R ≤ 8（SmallDestroyThreshold）：直接走逐个 `Destroy`（batch 机制固定开销 ~0.4μs 不值得）。测试要打到下面的 batch 路径必须传 > 8 个 handle（`kb-test-workflow.md` 坑点）
  - R == M：`ResetCount()` O(1)
  - R×5 < M（稀疏 <20%）：per-entity `RemoveAt`（从 entity record 查当前 row，swap-remove，更新 moved record）——与 for-loop 同算法但用 batch 收集的实体
  - R×5 ≥ M（密集 ≥20%）：单遍 hole-fill compact（尾部 survivor 填前部 dead row）
  - 当前 scratch 按实际批次惰性增长：首批 visited 按 slotCount，order/candidate 按候选数，group 按 `min(候选数, 已登记 archetype 数)` 上界（保留最小容量与倍增余量），row marks 在 storage mutation 前按实际密集压缩涉及的最大 `Archetype.EntityCount` 扩容；ctor、Create、Replay slot growth、EnsureCapacity 不提前分配这些数组。首次使用可分配，预热后复用。`FreeListAndDestroyScratchTests` 覆盖 largeSlots/tinyBatch、重复目标、密集压缩及 warm 0B；本轮完整验收见 `kb-safety-proof.md`。
  - collect 已验活并去重，到 grouping 之间仅修改 scratch；因此 grouping 直接读 record，不重复执行 `RequireLocation` 校验。首次 storage mutation 前整批预留 free-list，compact 后与 `Destroy(query)` 共用 `KillEntityRecords` 循环，仍按原输入顺序推进版本和回收 ID。单体 Destroy 的 scope 与校验不变。
  - 历史 crossover≈30%、≥50% batch 领先不是性能保证。每次创建新 World 的冷 span 调用仍计入首次 scratch 分配；`DestroyMany.Perf` 受检冷 span 已按扁平实现重定速度比底线，允许低于 1×，不再要求“必胜”。Query 与 Hero 门槛不变；校准规则、新旧阈值及历史失败原值见 `kb-safety-proof.md`。
- `World.Destroy(in QueryDescription)` 直接清空匹配 archetype：跳过 collection/grouping/compaction，按 archetype/row 顺序 kill record + push free-list，再 ResetCount。Query 会选中完整原型，无需 span 批次的额外 scratch；只销毁匹配实体，不扩展到组件所引用的其他实体。曾并存的同实现入口 `World.Clear(in QueryDescription)` 已于 2026-11-30 按"概念唯一"删除（破坏性变更）。

### 用户 API 分层（`MiniArch` namespace）

用户面 API 收敛在 `MiniArch` 根命名空间，`MiniArch.Core` 对用户不可见：

| 概念 | 公开定义 | 用户入口 |
|------|---------|---------|
| World | `MiniArch.World` | `new World()` / `new World(initialArchetypeCapacity: n, entityCapacity: m)`（第一个参数 2026-11-30 前叫 `chunkCapacity`） |
| Entity | `MiniArch.Entity` | `world.Create<T>()` |
| Query 描述 | `MiniArch.QueryDescription` | `new QueryDescription().With<T>()` / `.Exact()`（精确 archetype 匹配） |
| Query facade | `MiniArch.Query` (public struct) | `world.Query(desc)` → `GetChunks()` / `ForEachChunk` |
| 零分配 chunk job | `MiniArch.IChunkForEach` (public interface) | `query.ForEachChunk<TForEach>(ref job)` |
| Chunk 视图 | `ChunkView` (public readonly struct) | `chunk.GetSpan<T>()`（T 必须在该 chunk 的原型里） |
| 可选组件列 | `ChunkView.TryGetSpan<T>(out Span<T>)` | 缺 T 时返回 false + 空 span；取代 2026-11-30 删除的 `TryGetComponentIndex<T>` + `UnsafeGetComponentSpanAt<T>` |
| Singleton 实体查找 | `World.GetSingleton<T>()` | `world.GetSingleton<T>()`（找唯一含 T 的实体，O(archetypes)） |
| 批量销毁 | `World.Destroy(ReadOnlySpan<Entity>)` | 显式 entity span；dead/stale skip、去重、分组移除，不级联 |
| Archetype 级清空 | `World.Destroy(in QueryDescription)` | 直接 reset 匹配 archetype |
| 注册表指纹 | `MiniArch.ComponentSchema` (public static) | `ComponentSchema.Fingerprint()` |

### 销毁 API 选用指南

| API | 输入 | 当前作用范围 | 什么时候用 |
|-----|------|-------------|-----------|
| `Destroy(Entity)` | 单个 entity | 指定实体 | 销毁单个实体 |
| `Destroy(ReadOnlySpan<Entity>)` | entity 数组 | 显式提供的有效实体，重复目标去重 | 有一批 entity handle 要销毁 |
| `Destroy(in QueryDescription)` | query | 匹配 archetype 中的实体 | 按组件条件批量销毁，整原型 reset |

本页下方 DestroyMany 吞吐数字是层级删除前的**历史测量**，不是本轮性能数据。

**关键分层边界：**
- `MiniArch.Core.QueryCache`（原 `Core.Query`，2026-06-30 重命名）是 `internal sealed class`（`Core/QueryCache.cs:13`），用户不能接触。重命名消除了 public struct `MiniArch.Query` 与 internal class `Core.Query` 的命名空间碰撞
- **用户层无 advanced 入口**——batch/parallel 已在 `MiniArch.Query` 上直接提供；internal 的 `Query.Advanced` 也已于 2026-11-30 删除，内部代码经 `World.GetOrCreateQueryCache` 取 `QueryCache`。`Query.RefreshCount` 同日删除
- EachSpan API 已删除，统一走 `ChunkView.GetSpan<T>()`
- typed query 家族（`Query<T>`、`Query<T1,T2>` 等）已移除
- builder 风格 `World.Query()...Build()` 已移除
- `OrderByEntityId()` / `OrderByEntityIdDescending()` / `OrderByComponent<T>(Comparison<T>)` 在 `MiniArch.Query` facade 上提供。
  - `OrderByEntityId`：排序结果缓存在 `QueryCache` 上（不是池化数组），以数组长度（= 匹配实体数）+ 每次枚举按 chunk 算的 salted SplitMix64 fingerprint 校验；命中零分配，未命中分配新数组并排序。降序共用同一缓存，反向迭代。
  - `OrderByComponent<T>`：每次枚举把 `(值, Entity)` 按 chunk 读进 `ArrayPool` 租来的 `ComponentSortEntry<T>[]`，用 `Span.Sort(Comparison)` 排序。比较器 = 调用方的 comparison，相等时再比 `Entity.Id`，**顺序全序、与存储历史和 Save/Load 无关**（`BUG_OrderByComponent_ties_*`）；比较 delegate 每次 `OrderByComponent` 调用只建一次，重复枚举零分配。降序就是反转 comparison：`(a, b) => cmp(b, a)`。`OrderByComponent(IComparer)`、两个 `OrderByComponentDescending` 重载与 `ComparisonCache` 已于 2026-11-30 删除（`Array.Sort(IComparer)` 每次排序都会再包一个 delegate）
- `QueryDescription.Exact()` 启用精确 archetype 匹配（Flecs `Strict()` 等价）：只匹配 archetype 组件集合**严格等于** required 集合的实体。`WithAny<T>()` 在 exact 模式下被忽略。实现见 `Core/QueryCache.Matches()` 中的 count 检查。

**坑点：**
- `MiniArch.Query` 是 struct wrapper，不能用于 identity 断言
- `EachSpan` 引用会编译失败——改用 `chunk.GetSpan<T>()`
- `GetChunks()` 返回的 `ChunkView` 是 readonly struct，不能跨结构变更长期持有
- `GetSpan<T>()` 在 Release 由列偏移的数组下标检查拒绝缺失组件：两种存储模式下缺 T 都抛 `IndexOutOfRangeException`（Debug 先断言）。查询的 required 组件可以直接 `GetSpan`；只在部分原型里有的组件用 `TryGetSpan<T>`
- `GetSingleton<T>()` 是 O(archetypes) 全量扫描，仅用于"全局唯一组件"（设置/状态），不适合热路径；多实体访问走 Query

## 决策

### 2026-12-13 World 访问、常数时间 Query 热检查与整原型迁移

**结论**：对 `120020c`，24 项乱序读写吞吐几何平均 **+24.97%**，不是整帧收益。完整遍历分散的 64 个原型最多 +14.3%，未到 20%；顺序大循环已接近使用同一循环的数组对照。批量迁移只优化有序整组前缀，详见 `kb-command-stream.md`。

- `Archetype._columns` 按组件 id 存 `(Index, Offset)`。结构操作用稳定列号；`OffsetOf` 一次取当前字节偏移，空洞和越界都返回 −1。`IndexColumns()` 在构造与每次 `GrowFlat` 重填；晋升复用最终布局，后续各段同布局。`_columnByteOffsets` 仍服务于按列号复制。偏移和 ref 均不可跨结构变更保存。
- `Get/Set` 共用 `GetRef`，`TryGet`、`Has`、`EntityAccessor`、typed 创建和 `ChunkView` 直接取偏移。保留版本、存活与缺组件检查。尤其单 cell 必须在加 `row * size` **前**拒绝 −1，否则非首行可能静默访问相邻数据。`EntityAccessor` 仍只借用原型与行号，不缓存数组。
- 空间代价：旧映射每槽 4 B，现在 8 B；非空原型多约 `4 × (最高组件 id + 1)` B，高 id 稀疏签名也付费，非按实体收费。每 World 多一个共享计数对象，原型多一个引用；每 query 删除按匹配数增长的计数数组，不能保证总内存一定下降。见 `kb-query-invalidation.md`。

Release 同一程序，6 对 AB/BA，各侧中位数之比。以下为 ns/实体，双组件也是按实体计。原始数据 `docs/reports/2026-12-13-world-access.csv`，复现见 `kb-perf-harnesses.md`。

| 10 万单原型，乱序 | 旧 | 新 | 吞吐 |
|---|---:|---:|---:|
| Get | 7.300 | 5.748 | +27.0% |
| GetRef | 7.281 | 5.748 | +26.7% |
| TryGet | 7.201 | 5.816 | +23.8% |
| 两次 GetRef | 13.488 | 9.951 | +35.5% |
| Access 取两列 | 9.486 | 7.719 | +22.9% |
| Set | 8.077 | 6.824 | +18.4% |

- 上述六项按场景分别为：4096 热集 +28.36%，10 万单原型 +25.61%，10 万 64 原型 +25.57%，262144 跨两段 +20.48%。10 万单原型新版对照：纯 id 查数组 0.766、带 Version/Row 3.580；两者都不做 ECS 类型和存活定位，不能宣称随机读已到数组水平。
- 10 万单原型移动：数组 0.624、新 ECS 0.626（旧 0.623），共用带长度检查的 Span 循环。优先按 chunk 取两列后循环，同一实体随机取多列再考虑 `Access`。64 原型仅取 views 从约 57–63 降至 2.5–3.0 **ns/次**，但每块仍要取列并执行循环。完整移动 1024 实体 1.365 → 1.194（+14.3%），其中改成 63 空原型时 0.994 → 0.904（+10.0%），8192 实体 0.800 → 0.784（+2.0%），10 万仅 +0.8%。不为此改变空块可见性或新增查询 API。
- **未采用 12 B EntityRecord**：独立两原型模拟，三次中位数。把 16 B 中的引用改为整数 id，重绑定单字段虽快，但读取多一跳；10 万随机读 5.29 → 6.31，100 万 11.64 → 14.10 ns。单字段写不代表完整迁移，保留原布局。

### 2026-12-13 World 生命周期：free-id 批量移除与结构迁移

**结论**：消除了 real-id 集中取消时反复扫描并保序左移的二次开销。4096 个全取消的录制、发包、提交和副本回放合计吞吐为旧版 61.74 倍；这不是普通帧。无取消的同规模空实体换代 +21.8%。单原型窄行直接迁移 +24.4%，多原型、宽行及命令流迁移未普遍达到 20%。

**分配器不变量**：`_freeIds` 仍是有序栈。空闲时复用 16 B `EntityRecord` 的 `RowIndex` 记录栈位置，不增加每槽字段。`TryTakeFreeId` 同时核对 id 范围、未占用、版本、栈位置范围与 `_freeIds[index] == id`；reserved 也可能保留旧下标。取栈顶直接缩短，指定中段 O(1) 标 `-1`，不交换 survivor。只在一次 Submit 对齐或 Replay 内允许洞，此时逻辑空闲数为 `_freeIdCount - _freeHoles`。

- `CompactFreeIds` 从首洞起稳定收紧后缀并修正反向位置。Submit 按创建序收集仍空闲的取消项，再统一压缩、重压，成本为批次数加受影响后缀长度；scratch 复用 `_pendingBatch`（见 `kb-command-stream.md`）。
- Replay 仍逐条执行。placeholder 弹栈跳过尾洞，失败也在 `finally` 压缩，不撤销已生效的前缀。World 增加两个 int 记录首洞和洞数。压栈需扩容且至少半栈为洞或无法再扩时提前压缩，否则按几何增长；反复移除再释放可能提高保留容量。没有额外按 slot 分配的索引表，不意味着冷启动零开销。
- 迁移复用 edge 的存在性证明，按窄侧列数搬运，flat `RemoveAt` 内联，分段走独立 helper。`CopySmall` 优先 8/4 B，16 B 用非对齐 Vector128。没有给每个 edge 增加列号字段；尝试扩大缓存、合并 swap 与迁移循环均无稳定净收益。容量与尾槽契约见 `kb-chunk-storage.md`。

**证据**：`12fb2c1` → 本轮，5700X3D、Release、亲和性 0x5500，同一份 `CommandStream.Profile.dll` 只换 `MiniArch.dll`，每项 6 对独立进程交替 AB/BA。表为各侧中位 µs/帧；吞吐增益 = 旧耗时 / 新耗时 − 1。各项最终存活数、双校验和及适用时的末帧 wire 摘要一致，回放场景另验源与副本。复现见 `kb-perf-harnesses.md`；[生命周期 CSV](../docs/reports/2026-12-13-world-lifecycle.csv)（144 样本）。

| 场景 | 每帧工作（默认 4096 个） | 旧 | 新 | 吞吐增益或倍率 |
|---|---|---:|---:|---:|
| empty | 空创建 + 逐个销毁 | 88.212 | 40.280 | +119.0% |
| typed | Position + Health 创建，逐个销毁 | 73.239 | 67.589 | +8.4% |
| batch | 同上，改为 Destroy(span) | 70.641 | 71.255 | −0.9% |
| move | 单原型，逐帧交替 Add / Remove Velocity | 88.326 | 71.015 | +24.4% |
| move-multi | 两原型，固定乱序 | 110.987 | 93.319 | +18.9% |
| move-wide | 8192 个带 512 B 组件，乱序跨段 | 446.909 | 398.712 | +12.1% |
| move-stream | move 的录制 + Submit | 96.717 | 82.200 | +17.7% |
| churn | 换代，不取消；以下均含 SnapshotInto、Submit、Replay | 449.816 | 369.353 | +21.8% |
| prefix | 取消前 409 个 | 1367.067 | 367.454 | 3.72× |
| suffix | 取消后 409 个 | 568.858 | 362.492 | +56.9% |
| cancel-1024 | 按创建序取消全部 1024 个 | 902.946 | 57.483 | 15.71× |
| cancel-4096 | 按创建序取消全部 4096 个 | 13940.425 | 225.800 | 61.74× |

- 12 项稳态两侧均 0 B/帧、Gen0 为 0。除 batch 外各项 6/6 胜；batch 6/6 负（−3.2% 至 −0.3%）。typed 的创建段 38.780 → 39.698 µs，收益来自销毁（34.407 → 27.907）。不同阶段的中位数不可直接加总。
- 全取消 1024 → 4096，Submit 旧 570.529 → 9192.325 µs，新 5.250 → 20.900；Replay 旧 306.546 → 4650.525，新 26.275 → 104.525。工作量 4 倍，两段由约 16 倍、15 倍耗时降到约 4 倍。4096 项录制 54.300 → 54.525，SnapshotInto 45.700 → 46.100，变化不大。只改取消位置，前/后缀 Replay 从 1038.617/240.529 变为 172.533/169.637 µs。
- [原命令流矩阵复测 CSV](../docs/reports/2026-12-13-world-command-stream.csv)（另 144 样本）：原 12 项几何平均 +3.10%，不混入上述压力项。existing-add-remove +18.9%（6/6），mixed +5.4%，create-small4 +3.6%，create-destroy +2.4%。existing-set +0.5%（4/6，最差一对 −22.5%，不算稳定加速）；existing-set-multi −1.4%（0/6），set-three −1.9%（1/6）。两侧仅 snapshot-only 分配 16056 B/帧、每进程 4 次 Gen0，其他均零。
- 另测 `CommandBufferGame.Perf --scenario MiniStream --warmup 1 --measure 3`，同一 Release 程序换 DLL、同掩码，4 对 AB/BA。完整 tick 吞吐中位数：MiniStream 5979 → 6513（+8.93%），ParticleStorm 3738 → 4102（+9.74%），HeroLight 642032 → 667199（+3.92%），均 4/4 胜。此处按时间而非帧数停止，checksum 和堆差值不能跨版直接比较；HeroLight 两侧都有 Gen0，不据此宣称游戏帧零分配。

- 用 `ComponentType` 而不是直接用 `Type` 作为运行时 key
- 用 `Signature` 作为 archetype key，保证等价组件集合落在同一个 storage family
- Set/Add 的原地写入路径优先走 flat byte storage + component id → (列号, 字节偏移) direct map
- `World.Add<T>` 是 strict Add（组件不存在时添加，已存在时抛异常）；`World.Set<T>` 是严格 Set（组件不存在时抛异常）；`World.Remove<T>` 对缺失组件 no-op。重复写已有组件必须走 `Set<T>`。当前契约由 `TrickyEdgeCaseTests.Add_component_that_already_exists_throws` 覆盖。
- `World` 的 entity metadata 需要显式容量管理，不依赖 `List<T>` 自然扩容
- `default(Entity)` 不合法；真实实体从 `Version = 1` 起步
- 单实体带组件创建直接落到目标签名 archetype，不经过 `Create → Add` 迁移链
- Query 并发读优先用 copy-on-write 快照发布，而不是加锁
- Query snapshot 直接内联在 `QueryCache` 上（`_snapshotArchetypes`、`_snapshotChunkViews`、`_lastArchetypeCount`、`_lastGrowth`）
- **追加型缓冲只有一种增长策略**（2026-11-30）：`ArrayGrowth.EnsureLength(ref arr, length, min)` / `NextLength(current, length, min)` = `max(length, min, min(2·current, Array.MaxLength))`，检查内联、增长 `NoInlining`。CommandStream 的 stores/batch/pending/destroy/preflight 缓冲、ComponentStore、World 的 records/free ids/destroy scratch/replay map/Create 缓存、QueryCache、watch 与 `EntityVersionSet`、`EntityFieldResolver` 都用它（取代 `CommandStream.EnsureCapacity<T>` 与各处 `0x7FFFFFC7`/`0x40000000`/`maxArray` 魔数）。刻意不用它的：精确尺寸缓冲（`WorldStateSnapshot` 捕获/恢复目标、`_destroyRowMarks`）、`FrameDelta` 增长（禁改区）、`FrameLookup` 哈希表 rehash、Archetype 存储与段数组（增长形状决定 chunk 布局）
- **Archetype 支持单块/分段双模式**：单块模式下 Archetype = 1 个连续存储块；分段模式下 Archetype = N 个固定大小 Segment，详见 `kb-chunk-storage.md`
- **World 拆分为 partial 文件**（按职责分组），详见 `kb-architecture-review.md` §10。主文件保留字段声明、component 读写、Clone、Replay
- **Archetype 拆分为 partial 文件**：主文件保留字段/构造/metadata/edge cache/component index；Storage 文件负责所有存储操作
- **DebugMetrics 已删除**：YAGNI 清理，不再维护 debug 计数器和报告 API。替代方案：`ArchetypeStats` 纯快照式诊断（`World.GetArchetypeStats()`），零新增状态、零热路径开销。曾经的 `WorldStats`/`World.GetStats()` 只是 `EntityCount`/`EntityCapacity`/原型数的第二份表示，2026-11-30 删除（破坏性变更）
- ~~**ICommandRecorder 保留**~~ — 已删除（YAGNI）。测试层直接使用 `CommandStream`
- **Edge cache 内联**：增删目标缓存直接挂在 Archetype 上（`Archetype?[]` 按 componentId 直索引），无需独立 ArchetypeEdges 对象
- **迁移拷贝内联**：`CopyRowsAcrossEdge` 直接在 Archetype 上实现，无需 MigrationPlan class。两侧列都按签名排序，单组件边上只差一列：多出那一列之前列号相同，之后差 1，所以按列号逐列拷贝，不再按类型查列（2026-12-01 取代 `CopySharedComponentsFrom`）
- `EntityCount` 在所有构建配置下都只统计 **alive entity**；reserved pending id 不计入结果
- **Query 迭代顺序契约**（2026-07-19 由"创建顺序"升级为"签名排序"；2026-10-06 改用稳定类型身份，消除跨 World 注册顺序干扰）：
  - **Archetype 顺序** = 将每个签名内的组件类型身份按 ordinal 排序，再对身份序列做字典序比较，前缀相同则短签名在前。v5 可持久化类型的身份为精确 `AssemblyQualifiedName`；不得直接比较按运行时 `ComponentType.Value` 排列的成员。`PublishArchetypeSnapshot` 在新 archetype 发布时排序插入；原 `Signature`、组件列和 FrameDelta wire 仍使用运行时 ID。
  - 该顺序消除了 archetype 创建历史及其他 World 组件注册顺序的影响；同一 v5 World 状态经 Save→Load、Clone、RestoreState 后，archetype 顺序由组件身份集合决定。
  - **Entity 顺序（同一 archetype 内）** = entity 物理存储顺序（append 到末尾；删除用 swap-remove，末尾 survivor 补充到被删位置）；不同的本 World 结构变更历史仍可能改变行顺序。
  - **所有访问路径一致**：`foreach`、`GetChunks()` → `ChunkView.GetEntities()`、`World.Destroy(in QueryDescription)` 的回收次序三者一致；内部读者（internal `GetArchetypeSpan()` 后逐 chunk `GetChunkEntities`）同序。flat-entity 缓存删除后，所有读者都按 chunk 读同一份存储。
  - **确定性**：给定相同 World 状态与本 World 后续结构变更序列，其他 World 的存档加载先后不会改变默认 Query 顺序，也不会改变依赖该顺序的 `Destroy(query)` 回收次序。见 `QueryOrderingTests` 与跨进程存档回归。
  - entity enumerator、ChunkView/span 与 `EntityAccessor` 都是 unchecked borrow；借用期间禁止 Create/Destroy/Add/Remove/RestoreState。该约束不通过 World 全局版本或 Release 热路径检查兜底。
  - 如需不受结构变更历史影响的稳定顺序，使用 `OrderByEntityId()` / `OrderByEntityIdDescending()` / `OrderByComponent<T>()`（相等键按 `Entity.Id`）
  - 详见 `tests/MiniArch.Tests/Core/QueryOrderingTests.cs`
- `Destroy(ReadOnlySpan<Entity>)` / `Destroy(query)` 可用 `CanonicalChecksum`、`WorldDiff`、`WorldValidator` 以及 `WorldDigest` 的 occupancy/free-list/per-component 域与 guarded `for Destroy` 对照。partial batch remove 使用无序 hole-fill，因此物理 archetype row order 可不同；canonical hash 会忽略该 row order，但还会严格观察 initial archetype capacity（v5 header 字段，原称 chunk capacity）、全部 slots 与 free-list 顺序（空原型不进 canonical 内容，残留空原型不构成差异）。若测试只要求业务 entity 等价而允许这些持久化细节不同，应以 `WorldDiff` 和相关 domain digest 为准。
- **用户可触发的 public boundary 检查**（如 `AssertNotDisposed`、`RequireLocation`、Restore 跨 World 校验）在 Release 常开。internal helper 只有在同一控制流的前序阶段已建立不变量时才可省略部分重复检查；具体分层见 `kb-design-rationale.md` §3.11。
- **IsAlive 不含 AssertNotDisposed**：Dispose 后 `_entitySlotCount = 0` 使 bounds check 永远返回 false，语义正确（无活实体）且省一个分支。其他公共方法（Create/Destroy/Get 等）仍保留 `AssertNotDisposed`——它们在 disposed World 上会静默损坏状态
- **（历史）Clear 命名**：曾用 `World.Clear(in QueryDescription)` 表示"清空 archetype 容器"；它与 `Destroy(in QueryDescription)` 同实现，2026-11-30 已删除，只保留 `Destroy(in query)`
- **内部结构不变量检查**（如 `ChunkView.AssertValid`、`Archetype.AssertSegmentInvariants`）才使用 `[Conditional("DEBUG")]` / `Debug.Assert`。划分原则：用户错误 fail-fast，内部一致性只在 Debug 审计
- `[SkipLocalsInit]` + `AggressiveInlining` + `Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_data), offset)` 消除 JIT 边界检查
- Entity version 和 location 合并存储在 `EntityRecord[] _records`：`(Archetype, RowIndex, Version)` 16 字节紧凑布局。World free-list 与 rollback payload 的有序 free-list 均只存 `int` id（数组元素 8B→4B）；version 唯一取自 record。空闲时 RowIndex 缓存栈位置，reserved 时无效；LIFO 顺序以 free-list 为准，不能仅按 slot 或 version 推导；v5 仍写全部 slot versions + 有序 free ids，格式不变。此变化不等于整个 World 内存减半，也不声称 Query/Set 加速。
- flat byte storage 只面向 unmanaged 组件；含托管引用组件在 storage 构造时 fail fast
- `GetSingleton<T>()` 扫描 archetype 返回唯一含 T 的实体（singleton：恰好一个），取代旧的 `GetFirst<T>`（旧 API 只匹配单组件 `{T}` 原型，多组件原型实体被漏掉，语义误导）

## 认知模型

- 一条从 entity id 到 dense typed storage 的映射链
- 最重要的抽象：`World`（拆分为 partial）→ `Signature` → `Archetype`（拆分为 partial，Chunk 是其 readonly 视图）

### 最小示例（C#）

```csharp
// 1. 创建 world
var world = new World();

// 2. 带组件创建实体
var e = world.Create<Position, Velocity>();

// 3. 组件读写
ref var pos = ref world.GetRef<Position>(e);
pos.X += 1;

// 4. 结构变更
world.Add<Health>(e, new Health { Value = 100 });

// 5. 查询
var query = world.Query(new QueryDescription().With<Position>());
foreach (var chunk in query.GetChunks())
{
    var positions = chunk.GetSpan<Position>();
    for (var i = 0; i < chunk.Count; i++)
        positions[i].X += 1;
}

// 6. 销毁
world.Destroy(e);
```

> 完整 API 参考见源码 `MiniArch.Query` struct 和 `World` 方法。

## 入口

- 第一次读：`World.cs`（字段声明+component 读写）→ `World.EntityLifecycle.cs`（Create/Destroy）→ `World.StructuralChange.cs`（Add/Set/Remove）→ `Archetype.cs`（metadata+edge cache）→ `Archetype.Storage.cs`（存储操作）→ `ChunkView.cs`（公共视图）
- 用户 API 层：`ChunkView.cs`（公共 batch 视图）、`Query.cs`（用户 Query struct）
- EntityAccessor：`EntityAccessor.cs`（ref struct，单实体多组件直读）
- 修 bug：`World.EntityLifecycle.cs`（实体版本校验）→ `World.StructuralChange.cs`（迁移逻辑）→ `QueryCache.cs`（快照刷新逻辑）

## 坑点

- 单行迁移由 `MoveEntity(entity, sourceInfo, destination, extraColumn, isAdd)`（`World.StructuralChange.cs`，AggressiveInlining，返回目标行）完成：分配目标行、更新 record、沿窄侧签名拷贝共享列（宽侧跳过 `extraColumn`）、源行 swap-remove。`sourceInfo` 按值传入，仍持有旧位置，期间不执行用户代码。没有 try/catch 回滚——列号在移动前已解析，剩下的只是新行上的算术与 memcpy；异常区还会阻止内联（2026-11-30 删除，原 `MoveEntityCore`/`FinishMoveEntity`/`MoveEntityFromBytes` 合并）
- swap-remove 必须同时移动 entity 和每个组件列的对应 byte block（`Archetype.Storage.cs: RemoveAt(row, records)`，它自己修正被移动实体的 `RowIndex`）
- `RemoveAt(row, records, moveData: false)` 只移动 entity 列和 record，组件字节由调用方补：目前只有 `World.DestroyEachIfAlive`（CommandStream Submit 的 Destroy 阶段）这样用，它在最后从被搬动实体最初的行拷一次。别的调用方不要传 false，除非也能证明源行在补拷前不会被写（见 `kb-command-stream.md`“Submit 热点第二轮”）
- Archetype 扩容后 `_columnByteOffsets` 重新计算；`CopyRowsAcrossEdge` 在调用方 `AddEntity` 之后才解析两行各自的 chunk 数据基址与列偏移（每行一次），拷贝期间两侧都不会再分配，因此安全
- `CopyRowsAcrossEdge` 必须保持 `AggressiveInlining`（2026-12-02）：每行解析一次 chunk 基址后 IL 变大，不加标记时 JIT 不再把它内联进 `ApplyMixed`/`ApplyTypedAdd`，3 列的 addremove Submit 反而慢 7%；加上后 addtag8 −13%、addremove −3%。数字见 `kb-command-stream.md`“第三轮”
- `KillEntityRecords`（`Destroy(query)` 与 `Destroy(span)` 的批量记录回收）把 `_records`/`_freeIds`/`_freeIdCount` 读进局部变量再循环：record 写经过 byref，JIT 之后会重读所有字段。`Destroy(query)` 快约 10%；逐个路径 `KillEntityRecord` 共用同一个 `KillRecord` 体
- `Create<T...>` 如果复用 `Add` 迁移路径，会留下中间态 archetype
- Edge cache 用 `Archetype?[]` 按 componentId 直索引，当组件 ID 稀疏时数组可能膨胀
- Add/Set/Remove 的当前语义：`Add<T>` 组件已存在时抛异常，`Set<T>` 组件不存在时抛异常，`Remove<T>` 组件不存在时 no-op（详见 `kb-design-rationale.md` §2.9）
- `Destroy(span)` 与 `Destroy(query)` 都不沿普通 `Entity` 引用扩展销毁范围；调用方自行决定引用方或业务分组的清理（见 `kb-hierarchy-runtime.md`）
- Query 快照是非原子的，安全性依赖 volatile publish + "world 无并发写"前提
- `IsAlive` 必须和 `TryGetLocation` 共用同一条 version/location 校验链
- 性能验证必须看 Arch 对照数据，不能只看自己变快
- `EntityAccessor` 是 ref struct，不可装箱、不可存字段、不可捕获在 lambda 中
- 任意 entity-storage 结构变更后 cached row/count 都可能失效；`EntityAccessor`、entity enumerator、ChunkView/span 必须在变更前结束借用，不应为违约调用给 World 增加全局版本状态或 Release 热路径检查
- `GetSingleton<T>()` 取代了旧的 `GetFirst<T>()`：旧 API 用 `CreateArchetypeCache<T>` 缓存只命中单组件 `{T}` 原型；新 API 全量扫描，不再依赖该缓存
- DebugMetrics 相关的 `#if DEBUG` 计数累加语句已全部删除，不应再引用
- **同帧 `World.Destroy(e)` + `World.CreateEmpty()` 的 id 回收与 version 一致性**：Destroy 从 archetype swap-remove，递增被销毁 id 的 `EntityRecord.Version`、清空 Archetype、将压栈位置写入 RowIndex 并推入 id，并修正被搬迁实体的 record；CreateEmpty 弹出 id 后从 record 读取当前 version。free-list 不保存另一份 version。回归入口：`WorldLifecycleTests.Destroy_recycles_ids_safely`、`TrickyEdgeCaseTests.Destroy_and_recreate_cycle_preserves_correct_versions_across_many_iterations`；stale cancellation 不得扰动新代 id 由 `FreeListAndDestroyScratchTests` 覆盖。
- `DestroyMany.Perf`（`dotnet run -c Release --project tools/perf/DestroyMany.Perf`）稳态证明（热机 2s + 测量 3s，只测 destroy 阶段）。2026-07-10 本机 Release 数据：
  - **历史 Throughput（M=50000，6 场景；含已退役的 cascade workload）**：full dense 1.9×、query[1 arch] 2.3×、query[16 arch] 1.6×、full cascade 1.4×、partial cascade 1.5×、sparse 4/50000 ~0.8×（R≤8 走 fast path ≈ for-loop）
  - **历史 Clear(query)（M=40000）**：1 archetype **4.0× vs for**、**2.0× vs 当时的 Destroy(query)**；16 archetypes **3.8× vs for**、**2.0×**。之后两者合并为同一实现，2026-11-30 删除 `Clear(query)`，DestroyMany.Perf 不再单独测它
  - **Threshold sweep**：R≤8 fast path；R<M/5 per-entity RemoveAt（sparse）；R≥M/5 hole-fill compact（dense）。Batch crossover ≈30% 密度，≥50% 稳定领先
  - **Steady-state alloc（World 复用）**：batch Destroy(query) 0.0 B/op；for-loop ~1 MB/op
  - 多 segment/chunk 正确性：span batch 的 dense 路径（`CompactRemoveRows` 用末 chunk 的行填 chunk 0 的洞）由 `ChunkedRowMoveTests.Dense_multi_segment_batch_destroy_fills_chunk0_holes_from_the_last_chunk` 覆盖（> 8 个 handle）；query 路径由 `WorldLifecycleTests.Destroy_query_multi_segment_archetype_matches_materialized_loop` 覆盖。`WorldLifecycleTests.DestroyMany_multi_segment_partial_archetype_matches_loop_checksum` 只传 5 个 handle，≤ `SmallDestroyThreshold`，实际走逐个 `Destroy`，**不**覆盖 batch 路径（2026-11-30 最终审阅更正）
- **ArrayPool 稳态陷阱（历史测量）**：早期版本用 `ArrayPool.Rent/Return` ×7 做 scratch。冷启动测试（8 次迭代）因 JIT 编译成本掩盖了 ArrayPool 开销，显示 2-3× 加速。稳态测试（热机后跑 3 秒）揭示 7×Rent/Return + `clearArray(Archetype[])` 全量清零 + Dictionary 首次分配使 batch 比 for-loop 还慢（0.88×）。当时改用 World 构造函数预分配 scratch + 线性扫描 archetype，测得稳态 1.4-1.9×；当前改为按首次实际批次惰性扩容，不再在构造函数预建 scratch，不能把旧吞吐数字当本轮结果。教训：**不要用冷启动迭代数太少的方式测 batch API，ArrayPool 开销在 JIT 热了之后才显现。**

