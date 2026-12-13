---
title: Command Stream Runtime
module: MiniArch.Core CommandStream
description: CommandStream 的三段帧状态（pending 连续切片与 Clone 索引 / typed store / destroy）、consume-time 校验、Submit/Snapshot/Replay 确定性、写出期预算与回滚时间线契约
updated: 2026-12-13
---
# Command Stream Runtime

## 这个模块是干什么的

- `CommandStream` 是单线程、sealed、可内联的延迟录制器，也是 Submit、Snapshot、Replay、pending materialize 与 component store 的唯一 owner。
- record 与 consume 都由调用线程独占；并行计算应在调用方汇总后交给一个 `CommandStream`。
- `FrameDelta` 是可序列化操作序列；端到端帧同步见 `kb-lockstep-playbook.md`。
- **2026-11-30 收敛（结论）**：只有一种创建实体的方式（`Create()` + `Add<T>()`，`CreateMany` 已删除）；entity-id 模式在构造时固定（`new CommandStream(world, deferredEntities: true)`），一帧不能混用 placeholder 与 real-id create；real-id delta 不能 Replay 回产生它的 World（producer 用 `Submit` 应用自己的帧）；`Snapshot()` = `new FrameDelta()` + `SnapshotInto`。
- **2026-11-30 第二轮简化（结论）**：删除 `SubmitAndSnapshotAsync` / `SubmitAndSnapshotIntoAsync` 及 `FrozenState` 双缓冲；删除 FrameDelta 预算预检（超预算改由写出期逐 op 检查拒绝）；pending 实体的组件在录制时折叠成每类型一个最终值。权威 host 用 `SnapshotInto` + `Submit`。同一录制帧的 Snapshot 字节不变（4800 个随机帧逐字节对照），性能见下文“2026-11-30 第二轮简化 A/B”。

## 架构

核心文件：

| 文件 | 职责 |
|---|---|
| `CommandStream.cs` | 帧状态字段（三段：pending batch 切片、typed store、destroy 列表）、构造时固定的 `_deferredEntities`、record helper、Clone、Clear、`ResetFrame`、deferred 解析 |
| `CommandStream.Record.cs` | public mutator；existing component command 的无锁 append |
| `CommandStream.Pending.cs` | pending batch 区间（录制时折叠）、materialize（4 个物化计划）、`EmitPendingEntities` 写出 |
| `CommandStream.ComponentStore.cs` | typed entries、stale prune、preflight、apply/emit |
| `EntityFieldResolver.cs` | Entity-bearing component graph validation、actual CLR offsets、InlineArray stride、in-place resolution |
| `CommandStream.Submit.cs` | Validate/Submit/Snapshot/Replay、consume preparation |

这些文件组成唯一的 `public sealed partial class CommandStream`。帧状态直接是 `CommandStream` 的字段：原 `FrozenState` 只为 async 后台线程换出整帧而存在，随 async API 一起删除。

### 数据流

```text
Create/Clone ──→ pending batch ──→ materialize or emit Create
Add/Set/Remove(existing) ──→ ComponentStore<T> ──→ 按需预过滤 → (flag 驱动 Entity 引用守卫) → apply/emit
Destroy ──→ destroy list ──→ entity-shape wire 守卫 → final phase
```

Submit 的 typed apply (`ApplyPrepared`) 与 Snapshot 的 wire emit (`EmitPrepared`) 消费相同的已准备帧，阶段顺序统一为：Create → Component Ops → Destroy。改变阶段或集合顺序前，必须证明 Submit 与 Snapshot→Replay 仍收敛且 free-list 演化一致。

## 决策

### 整原型迁移与标量回退（2026-12-13）

`ComponentStore<T>.ApplyToWorld` 对首条非 Set 且至少两条的 store 尝试 `MoveWholeArchetypes`。仅消费连续的整组前缀，不排序、不建迁移计划。每组必须从存活的第 0 行开始，已有对应 Add/Remove edge，源和目标均 flat，目标无需扩容。先逐项对齐所有源行的操作和完整句柄（含 Version）。

整组验证通过才按原序 `PlaceEntityInArchetype`，与单行共用 `CopyRowsAcrossEdge`，Add 再写新列，最后清空源计数。标量路径也会依次追加这些行，源端无幸存者，故不需要模拟中途 swap。任何条件不满足就从未处理位置按原循环执行，不再尝试后缀；stale、重复 Add 的失败点和已施加前缀不变。Replay 仍按原语义执行；`WorldAccessTests` 比对两种 checksum、逐行值、逆序尾部、slot 复用和异常前缀。

`120020c` → 新版，4096 个实体交替 Add/Remove，6 对中位数，录制 + Submit（µs/帧）：单原型 `move-stream` 83.848 → 33.131（2.53×），两个有序组 87.607 → 33.484（2.62×）。交替不同排列以免下帧恰好按物理序时 98.455 → 98.887（−0.4%）；直接逐行迁移三项 +0.0%～+0.3%。旧命令流 12 项 4 对几何平均 −0.13%，其中 `snapshot-only` −3.0%（四对均慢），不能把整组收益推广到任意混合帧。原始数据 `docs/reports/2026-12-13-world-access-lifecycle.csv`、`docs/reports/2026-12-13-world-access-stream.csv`。

额外单测 `--matrix snapshot-only` 12 对 AB/BA（同程序和核，独立进程，`docs/reports/2026-12-13-world-access-snapshot-recheck.csv`）：11 对变慢，整帧中位数 9.851 → 10.043 µs（吞吐 −1.91%），分段中 Snapshot 6.345 → 6.573 µs，分配仍为 16056 B/帧。此场景是 1000 次 Set + 新建 delta + Clear，不执行 Submit；不能归因于整组移动，未确定具体原因。

### real-id 取消与 Replay（2026-12-13）

录制时立即按取消序释放，wire 按创建序 Release。`AlignCancelledBatchFreeListOrder` 只取仍处于取消后版本且仍空闲的 id，暂存在预检后不再查询的 `_pendingBatch` 前缀；每个 id 最多匹配一次。`RepushFreeIds` 稳定压缩后按创建序追加，不需扩容。deferred 无此步骤。Replay 即使中途失败也在 finally 压缩，保留已施加的前缀。原理、性能及内存边界见 `kb-core-ecs.md`。

### record 与 consume 只有一个 owner

`CommandStream` 直接拥有 `Create/Track/Add/Set/Remove/Destroy/Clone` 与全部 consume API。删除并行录制后，原本只为两个策略共享实现而存在的 public base 没有独立身份或生命周期，因此与并行 recorder 一并删除，不保留兼容 shim。

### pending entity 折叠为最终创建状态

每个 pending 实体在 `_batchComps` 占用连续的 `[Start, Start + Count)`，`ComponentSlice(Type, Offset, Size)` 指向 `_batchBuf` 的值。相同类型直接覆盖，Remove 保序左移，`Limit` 只记录预留或腾出的空间，实际占用终点为 `max(Start + Count, Limit)`；`TypeBits` 是按 id % 64 的否定过滤器，命中仍验完整 id。最新批次在尾部按需追加，交错写满时 `ExtendRange` 按几何级数扩区间，只移动元数据。`_sliceEnd` 含废弃范围和预留量，是容量提示，不代表 wire 字节数。

- `MaterializePendingBatches` 按插入序匹配 4 槽计划，`Archetype.WritePendingRow` 每行只解析一次 chunk。`EmitCreate` 已升序时直接取切片，否则复制排序；不可就地排序，因为快照后仍能编辑、Clone，且 placeholder 预检按最新插入优先报告首错。
- materialized Clone 从源行拷入，再叠加该实体的已有命令。超过 16 条 Destroy 后，按 Clone 需求增量建立完整句柄集合。每类 store 大于 32 条且反复扫描时才建立实体 → 首尾命令索引，`_next` 保持同实体的原顺序（尤其 Remove 后重加）；prune 移位或 Clear 必须丢弃索引。两者以额外常驻容量换取避免每次 Clone 都全表扫描。

- 中间 Add→Remove、重复 Set 不产生独立 Watch transition/value event；被覆盖的旧值不再存在，自然不参与解析或预检。
- `Destroy(pending)` 取消创建，并按确定性顺序释放 reservation；取消后的句柄不能再作为命令目标。对这种非法序列，不承诺所有录制/消费入口统一容错，校验边界拒绝属于预期。其他有效组件值若仍引用该 placeholder，会在 allocator/target 变化前 fail-fast。
- **（2026-11-30 删除）`CreateMany`**：曾是 8 个泛型重载 + `ICreateManyWriter<...>` 的批量初始化 API，带一套 `CreateManyGroup` 机制（group 一致性/重复 writer 类型的特殊拒绝、bulk `AllocateRows(n)`）。它是 pending batch 的第二种表示，bulk 分配还让 chunk 布局随创建路径变化；仓库外无使用者。现在批量创建就是连续 `Create()` + `Add<T>()`，consume 期的 4 槽物化计划复用 schema/archetype/列查找。组件 ID ≥512 是合法输入，由 `HighComponentIdCommandStreamTests.Pending_create_accepts_component_id_above_511` 覆盖。

### existing component command 在 consume 时判定存活

`Add/Set/Remove` 录制 existing handle 时不读取 World。按完整 `Entity(Id, Version)` 丢弃录制时或录制后失活的命令。`StoreId<T>.Value` 是可由 JIT 折叠的 int，直索引 `_stores`，无二槽 LRU。

- `Validate`、`Snapshot[Into]` 均先 `PrepareStores → Prune`。`Submit` **有 pending 或引用守卫标记时**也必须先 prune：否则先创建可能复活失效句柄，或失效命令的无效引用可能导致误拒。
- 其余 `Submit` 的存活集合到最终 Destroy 前不变，`ApplyToWorld` 边判活边应用，不存储位置数组。只在连续 Set 期间复用同原型的平坦列基址，Add/Remove 必须使之失效，再走独立的非内联 helper，避免占用 Set 循环的内联预算；`applied |= ...` 不可改成短路或。所有 store 命令都 stale 且无其他工作时返回 false，清空 store 与帧戳，但不消费等待 Replay 的注册。`CommandStreamStorageTests` 覆盖这些边界。
- `Validate` 对每个类型的前缀 Set 直接检查存在性；遇到首个结构操作才开始按实体模拟存在性。

pending/foreign placeholder 的 `IsPlaceholder` 仍在 record 阶段用于本地分流；它不是 World liveness 检查。

回归入口：

- `BUG_stale_existing_entity_set_is_skipped_so_submit_matches_replay`
- `BUG_existing_entity_that_becomes_stale_before_consume_is_skipped_so_submit_matches_replay`
- （async 版 `SubmitAndSnapshotAsync_skips_..._before_consume` 2026-11-30 删除，与上一条重复）

### 零校验契约与 `Validate()`（2026-08-06）

**默认语义：CommandStream 的 Submit/Snapshot 路径不做语义校验**（组件存在性等）。语义校验由 `public void Validate()` 显式提供；它幂等、声明无副作用，并在首个违规处抛 `InvalidOperationException`（错误消息含实体 id + 组件类型）。

- **`Validate()` 保证**：占位符生命周期（batch last-wins dedup + store lazy-offsets、deferred-aware）、组件 store strict presence（Add 必须缺失 / Set 必须存在 / Remove 缺失 no-op）；只准备 stream 内部 scratch，不消费命令、不改 World/free-list。cancelled-batch free-list alignment 只在真正 consume 时执行。
- **`Validate()` 不覆盖**：slot reservation（每个 consume 入口首步、只跑一次的 `PreValidatePendingSlots()`；其后的 `AlignCancelledBatchFreeListOrder` 只重推 free entry、`ResolveDeferredCreates` 只预留 fresh id，都不能释放 pending slot，所以 2026-11-30 删掉了第二次调用）、FrameDelta 预算（`Snapshot`/`SnapshotInto` 写出时逐 op 检查）。
- **不调 Validate 的后果**：组件存在性违规在 apply 期抛（消息统一 `"Entity {X} does not have component {T}."`），**部分应用**（前序 batch/store 已落地，reserved ids 由内部清理释放）。

#### 库能力守卫（P0 裁决，不可移入 Validate）

未知/已取消占位符引用（`Entity(-1, seq)`）、非法显式 entity shape 与真正不可解析布局（例如 Entity-bearing `LayoutKind.Auto`）**绝不落库/落 wire**——这是 lockstep 分叉防线（源端静默应用/发出 → 副本 Replay/`FrameDelta.Validate()` 拒绝），不是组件存在性等语义校验。Nested Entity 本身合法，必须由 source 与 Replay 使用同一完整 offsets 合同发现并解析：

- **record 期泛型静态探测**：`FieldKinds<T>`（`static readonly bool HasEntityFields` + `static readonly int[] Offsets` + 静态 ctor，ctor 永不抛——布局失败保守置 `HasEntityFields=true`，由扫描器抛）；无 Entity 字段类型每值 1 次 static 读 + 1 分支。探测点 = `WritePendingComponent<T>`（batch 写前）+ `CommandStream.Add/Set<T>` 的 store 分支。
- **Clone raw 导入探测（非泛型）**：Clone 从 World/raw archetype 复制字节时无泛型类型可用，走 `FlagFrameIfMayContainPlaceholder(ComponentType, ReadOnlySpan<byte>)`：`GetOffsets` 返回完整 nested/InlineArray offsets，仅在实际 Entity 字段为 placeholder 时置 flag（值探测）；真正布局失败（例如 Entity-bearing `LayoutKind.Auto`）保守置 flag但 Clone 期不抛（布局错误由 consume 扫描器在原有时机抛）；flag 已为 1 直接返回。探测点是 `CloneMaterializedComponents` 叠加 store overlay（`OverlayEntityEntries`）之后 clone 切片里的**最终有效 values**，而不是可能被 overlay 覆盖/移除的旧 World 值（2026-12-01 起不再有 `ComponentMerger`，overlay 直接更新待创建值）。`CopyComponentsFromBatch`（pending source clone）的字节源均由已探测的提交路径产生，无需重复探测。
- **显式 endpoint 探测**：Destroy 的非法 shape 置同一 flag；普通 `Entity` 组件引用仍走现有 resolver。合法 real 只做可内联 `Entity.IsValid` 分支，flag 已置位后不重复写入。
- **帧级 flag**：`_mayNeedEntityReferencePreflight` 是单线程录制状态中的单调 `bool`，由 record 路径置位、`ResetFrame` 复位。
- **consume 扫描器**：Submit/Snapshot/SnapshotInto 在 reserve/free-list/materialize/emit **前**调 `PreflightEntityReferences()`——首行读 flag，`false` 直接 return；`true` 时扫描有效的显式目标与 component refs/layout。batch 扫描（`RejectBatchEmbeddedPlaceholders`）与 `ResolveDeferredCreates` 同形：逆序扫描每个未取消 batch 的组件切片（每类型一个最终值）→ `GetOffsets` → `RejectEmbeddedPlaceholders`；per-stream 的 `_scanFieldKind` 字节判定缓存已删除（重复了 `EntityFieldResolver` 的全局缓存）。store 侧 lazy-offsets；deferred-aware：同帧合法 placeholder 放行。`GetOffsets` 返回完整 nested/InlineArray offsets；只有 Entity-bearing Auto 或真正无法解析的布局失败。**原子拒绝**：失败不消耗 id/version（v1 保留）、不会发出本地 `FrameDelta.Validate()` 拒绝的 wire。
- `Validate()` 绕过 flag 全量扫（`useFlagFastPath: false`，用户显式调用）。

#### 5.2 nested Entity offsets 合同

- cold scan 递归验证 Entity-bearing layout，再用实际 CLR managed field offsets 收集绝对偏移；InlineArray 使用 `ComponentSizeCache.GetSize(elementType)` 作为 stride，不使用 marshaling size。
- 每条递归路径使用 recursion stack（进入 Add、finally Remove），结果排序、去重并验证 Entity range 位于 root component size 内；exact explicit alias 可去重，partial overlap 拒绝。
- `CommandStream`、Snapshot、`FrameDelta.Validate()`、Replay 与 Clone 共享同一缓存 offsets。Nested Entity 不是天然非法；source 与 Replay 必须发现并解析同一完整 offsets 集合，否则会产生 lockstep 分叉。

**历史**：preflight 序列（0fca3eb，2026-07-25 引入 Submit 隐式 4 项 preflight）→ 08-05 flag 优化（`MayContainPlaceholder` record 探测 + 帧级 flag）→ **08-06 语义校验抽为 `Validate()` + 守卫保留**（探测改 `FieldKinds<T>` 泛型静态，修复 P0#1/P0#2）。期间两版统一扫描器性能实验（-7.6% / -5.4%）后定稿为 flag 驱动方案（-3~-6% 噪声带，门控 A/B 见 `kb-hero-pipeline-regression.md`）；当时扫描器自带的字节判定缓存已于 2026-11-30 删除（见上条）。

Set-only 且全 store 无结构命令时，`PrepareForConsume` 在 prune stale entity 的同时构建 Set location cache，Apply 复用 row/archetype，避免第二次读取 `EntityRecord`。cache 是单一状态机：`None`、`UniformArchetype`、`PerEntryArchetype`。任一 component store 含 Add/Remove 时全局禁用 row cache（`BUG_set_preflight_row_cache_is_disabled_when_any_store_is_structural`）。

这些守卫防止已知用户契约错误导致 lockstep 分叉或部分提交，但不是通用事务系统。灾难性异常或未建模的内部失败仍不承诺 rollback；Replay 也没有通用事务语义。

### 已删除：async submit+snapshot（2026-11-30）

`SubmitAndSnapshotAsync()` / `SubmitAndSnapshotIntoAsync(FrameDelta)` 及其 `FrozenState` 双缓冲（`_frozen/_spareFrozen/_pendingFrozen`、`SwapOutState`、后台写出 worker、失败时等待 worker 再回收）已删除。权威 host 的替代写法是 real-id stream 上 `SnapshotInto(delta)` 再 `Submit()`，产物与原 async 在 real-id stream 上的产物逐字节相同。`deferredEntities: true` 的 stream 不再能产出 real-id delta：lockstep peer 一律交换 placeholder delta。

删除理由：没有真实用户（只有 demo slice 8 与 soak `--async`）。稳态立即等待时它不比同步快（见“2026-11-30 稳态 consume 路径对照”）。每次调用分配 Task 与装箱 tuple。它还是一串连带复杂度的根源：预算必须在动 allocator 之前预检、未解析 placeholder 按最大 wire 宽度计费、“placeholder 流产出 real-id 输出”的特例分支、worker 失败所有权。它唯一的稳态价值是把编码挪到后台线程；若将来真有权威服务器需要，应只为 real-id stream 加一个精简版。

### deferred entity 两种模式（构造时固定）

| 构造 | `Create()` 返回 | Snapshot 产物 | 用途 |
|---|---|---|---|
| `new CommandStream(world)`（`deferredEntities: false`） | World 预留的 real Entity | real-id delta | 单 host / authoritative server |
| `new CommandStream(world, deferredEntities: true)` | `Entity(-1, seq)` placeholder | placeholder delta | 独立 World 的多 host lockstep |

- **模式在 stream 生命周期内不变**（2026-11-30，`readonly _deferredEntities`；公开的可写 `DeferredEntities` 属性已删除）。旧的可变属性允许一帧内混用两种 create，real-id wire 假设 batch 顺序等于 source 分配顺序，混用帧会产出副本无法 Replay 的 delta（已核实的 C4 witness）；为此存在的 `ThrowIfSnapshotHasImmediateEntities` 与 real-id 模式下 deferred 解析的特例一并删除。`DeferredCreateTests.Entity_id_mode_is_fixed_at_construction` 记录该合同。
- placeholder 只在当前 stream/batch 内有效。跨帧持有解析结果使用 `EntitySlot` + `Track()`；不要手写 placeholder→real map。

### FrameDelta 结构与预算边界

非层级 opcode 的数值/格式保持；旧 `0x04`/`0x05`（AddChild/RemoveChild）必须在可避免的 World 修改前明确拒绝，不能忽略或重编号。旧关系数据迁移见 `kb-hierarchy-runtime.md`。

生产端与消费端共享硬上限：`MaxOpsPerFrame = 1_000_000`、`MaxFrameBytes = 16 MiB`（固定值；超限消息不再建议"调大上限"：producer 侧提示拆帧或减少 payload，receiver 侧只陈述违规，`Deserialize` 的 `ArgumentException.ParamName` 为 `wire`）。操作数属性是 `FrameDelta.OperationCount`（原 `DeltaCount`）。op 数上限只在两处检查（2026-12-05 起）：writer 的 `BeginOperation`（满额即拒绝写入）与 `Deserialize` 的结构扫描 `CountOperations`（唯一的 wire → delta 入口）；`OpDecoder` 不再逐 op 计数，所以测试里直接构造 `_buffer` 的 delta 不受这个上限保护（它们远低于上限，op 数也不是内存安全前提）。

**写出期预算（2026-11-30 起，取代预算预检）**：每个 `FrameDelta.Add*` 先算出整条 op 的字节数，一次检查帧预算与缓冲容量（`BeginOperation`），再从该位置写字段；varint 写入是带边界检查的数组写，payload 经 span 拷贝，尺寸算错只会抛异常、不会越界写（这取代了原 `WriteDataUnsafe` 内层 `Grow` 安全网）。`Snapshot`/`SnapshotInto` 写出本身不动 World、不动录制帧，所以超预算只需清空 target：**`SnapshotInto` 遇到超预算帧会让 target 变空**，其他拒绝（stale 帧、非法 Destroy 端点、cancelled/unknown placeholder、不可解析布局）发生在 `target.Clear()` 之前，target 不变；之后同一帧仍可 `Submit`。原预算预检（`FrameDelta.Budget`、`BudgetSink`/`WriterSink`/`IPendingEntitySink`、`IsFrameDeltaWithinUpperBound`、store 的 `AccumulateDeltaBudget` 等、未解析 placeholder 的最大宽度计费）只因 async 要在 allocator 变动前判定而存在，已一并删除。producer 仍不会返回副本 Replay 会拒绝的 dangling-placeholder delta：那由 `PreflightEntityReferences` 守住。

不可信 wire 在 Replay 前必须调用 `FrameDelta.Validate()`。验证器保证 delta 自身满足：

- 每个 `Reserve` 都在同一 delta 内以 `Create` 或 `Release` 结束；
- placeholder 与同 delta 中被 reserve 的 real entity 不能在 `Create` 前成为操作目标，release 后也不能再被操作；
- public operation entity 的 real version 必须大于 0；
- Create/Add/Set/Remove 引用的 component type 必须已注册，payload 大小必须匹配；
- component payload 内的 placeholder `Entity` 字段必须已有前置 Reserve 映射；
- Create payload 内的 component type 不重复。

这些是 wire 自身契约，不证明 target World allocator/free-list 与该历史兼容，也不提供 Replay rollback。

real-id Replay 的 reservation（`EnsureReplayReservation`）只接受两种状态：version 相同的 free-list slot（从 free list 取出），或 `Id == slotCount && Version == 1` 的紧邻 fresh slot（按倍增增长存储）。其他状态——包括 target 上已有的未完成 reservation——在任何 ID/reservation mutation 前 fail-fast，消息为 "...outstanding reservation on the target: a real-id producer applies its own frame with Submit, not Replay"。2026-11-30 起删除了"同一 handle 已被 source producer 预留"的豁免：producer 用 `Submit` 应用自己的帧；中继/镜像应 Replay 到另一个 World（如 `WorldClone`）或反序列化副本。合同测试 `Contract_real_id_self_replay_is_rejected_before_any_mutation`（3 例）。该局部原子性不等于后续 Replay 操作具有通用 rollback。

Replay 的 Entity 字段解析在**目标 cell 内**完成（2026-11-30）：Create/Add/Set 先把 payload 写进目标列（`ApplyRawAdd`/`ApplyRawSet`，Create 逐列写），Entity-bearing 类型再定位该 cell（`GetWritableComponentBytes`）原地 `ResolveInPlace`；不再租 per-op scratch、不再 `fixed`/`try-finally`，delta buffer 从不被修改。代价：不可解析的嵌入 placeholder 现在在组件写入**之后**才抛——Replay 本就不是事务，`FrameDelta.Validate()` 会提前拒绝这类 delta。Replay 的 Destroy 为 `DestroyIfAlive`；entity 存储只经 reservation 按倍增增长（删除了 `PreScanForCapacity` 预扫描）。

## 性能门禁

先用专用 runner 判断 record/submit/snapshot/clear 哪段主导：

```powershell
dotnet build -c Release tools/perf/CommandStream.Profile/CommandStream.Profile.csproj
dotnet run -c Release --no-build --project tools/perf/CommandStream.Profile -- --list
dotnet run -c Release --no-build --project tools/perf/CommandStream.Profile -- --scenario existing-set --warmup 3 --measure 10
```

规则：

- runtime 改动后先重建 profiler 输出，再使用 `--no-build`；否则可能测到旧 `MiniArch.dll`。
- 基准独占进程运行，不与 build/test 并发。
- 每个候选至少三次，看端到端中位数和阶段占比；不以单次幸运值闭环。
- 改 `src/MiniArch/` 后仍要跑 `HeroComing.Perf --check-baseline`。

2026-07-15 consume-time liveness 候选的有效 A/B：`existing-set` 中位数 11036.2 → 11759.0 ticks/s（+6.5%），`snapshot-only` 72284.8 → 74160.9（+2.6%）；JIT record loop 保持完整内联。完整数据见本轮 evidence 文档。

2026-08-29 删除并行 recorder 后的简化 A/B：同时把预检 flag 去原子化并将 `CreateCore()` 折进 public `Create()` 时 Attack 门禁降至 840.7 rounds/s；回退两项后为 1246.8，随后只重做 flag 去原子化为 1206.8。故保留可内联的 `Create()` → `CreateCore()` 边界；在有更干净的独立证据前不再折叠。

历史测量（2026-08-30，含现已退役的 hierarchy 分支）：materialized source 的 archetype 已按 signature column 保存 `_elementSizes`，当时的 Clone 减少了每个 component 的 `ComponentType → Type → ComponentSizeCache` 字典查询；当时无 World children 和 hierarchy overlay 的路径也避免临时 child buffer 租还。Release、固定 CPU affinity、4 个 16B component、4096 clones/batch、100 批 warmup + 101 批取中位数、3 个独立进程的 record+submit 测量中，跨进程中位数由约 959.3 ns/clone 降至 661.8 ns/clone（-31.0%），其中 Clone record 由 600.4 降至 328.2 ns/clone（-45.3%），稳态仍为 0 B/clone。该次测量不能作为扁平 Clone 的新性能声明。

已退役的 subtree Clone 曾有以下历史成本（不适用于当前单实体 Clone）：virtual hierarchy 需要 parent→children 观察，却反复扫描 child-keyed `HierarchyByChild`；同一批次重复克隆 subtree 时，前面 clone 生成的 hierarchy intent 也会扩大后续扫描。当时若要继续优化需改变索引/ownership，而不是再加局部 cache；该需求现在已退役。当时 children/visited 的 pooled buffer 已可按需增长，`>32` 宽树和深树不再截断或越界；materialized component scratch 在 `>64` components 时也转用池化数组，常见的 ≤64 路径仍保持 stackalloc。

旧版 consume prune 必须同时刷新 stream 的 store-dirty 汇总（2026-12-13 改由帧戳与 apply 结果表达）。若 stale-only entries 全被删除，`Submit()` 返回 `false`、Snapshot 为空；delayed-stale 与 consume 前 ID reuse 回归共同守卫该契约。

### 2026-08-31 当前热点复核

设施修复前 Release 专项 runner 的三进程中位数：`existing-set` 约 13.9k ticks/s（record 58%、submit 42%），`existing-set-multi` 约 9.5k（record 41%、submit 59%），`existing-add-remove` 约 2.46k（record 10%、submit 90%），稳态 `create-destroy` 约 23.2k（record 27%、submit 73%）。纯 Set 的叶子采样只剩 direct apply 与 prune/cache build，继续改 record/JIT 形状的风险高；结构迁移的大头属于 `World`/`Archetype` owner，不应包装成 CommandStream 微优化。

真实 `HeroComing.Perf` Movement 的 8 秒 CPU sampling 中，`CommandStream.Submit` inclusive 约 49.4%；其中 pending materialize 是最明确的 CommandStream 内部热点（`MaterializePendingBatches` inclusive 20.4%、`MaterializeFromBatchBuffer` 16.8%、`DeduplicateBatchChain` 2.5%，后者 2026-11-30 随录制期折叠删除），而 component store 下的 `ApplyTypedAdd` / `MoveEntityCore`（2026-11-30 起合并为 `MoveEntity`）/ shared-column copy 是 World 存储迁移成本。当前优先证据方向因此是：

1. 普通 homogeneous pending Create 是否能在 consume 期复用同一 schema/archetype/column metadata；先与当时的 `CreateMany` bulk path（2026-11-30 已删除）按真实小批量和 1k/10k 批量对照，未达到端到端门槛不新增自动分组状态。
2. create-heavy Snapshot emit：当时 budget 与 emit 都逐实体 collect/sort，且逐实体租还 `RawComponentValue[]`。（2026-11-30 已解决：预算 pass 删除，`EmitCreate` 用复用的 `_createScratch`，capacity hint 计入 pending create。）
3. `Stores` 全表扫描只在 8/64/256 注册类型斜率成立时再引入 active-store 机制；当时的 `_hasStoreCommands` 已于 2026-12-13 删除。

同日审计发现旧 `CommandStream.Profile` 不能裁决小于约 5% 的差异：吞吐分母使用名义 `measureSec`，阶段计数的“ns”实际是 µs，测量循环周期调用 `GC.GetTotalMemory(false)`，`Checksum` 未被消费，单场景过滤仍会构造前序场景，trace ready 在 attach delay/warmup 之前；`create-small4` / `create-duplicates` 还会让 World 无界增长（短测曾达约 1490 万 / 1680 万 live entities、+769MB / +1465MB heap）。设施现已改用实际 elapsed 与正确的 ns→µs 输出，在热循环外测 heap 并消费结果 oracle，先按名字过滤，两个 create 场景改为 2000 live 的环形稳态；profile start/stop marker 也把 trace 限定在目标场景 warmup 后的 measurement 内。旧口径的所有 ticks/s 与新结果不得直接横比；未改变 workload 的场景，其旧 phase 百分比只依赖同一错误单位下的 phase sums，仍可作为方向性证据，两个 create 场景则连百分比也不可横比。

CPU 频率与后台进程会让独立进程结果明显波动。候选 A/B 应使用同一 affinity、预构建二进制和 AB/BA 交错配对，至少 7 对；按每对 `candidate/baseline` 比值取中位，并要求至少 5/7 同方向。Defender 或其他后台负载污染的 pair 丢弃，单次更快不算证据。

### 2026-09-01 homogeneous pending Create run

> 2026-12-01 起被物化计划取代（见“同日续四”；2026-12-02 起计划不再按 MRU 排序，见“Submit 热点第二轮”）：run 探测、`blockedRawCount`、`MaterializePending` 与 World 的 raw / raw-at-columns 入口都已删除。以下为历史记录；逐实体 `PlaceEntityInArchetype` + `AllocateRows(1)` 的约束仍然成立。

普通 pending Create 现在只在 consume 期识别连续至少两个相同 simple schema 的 run，并复用一次 types、mask、archetype 与 column lookup。simple schema 要求组件数为 1..512、无 high-id，且链上 type 顺序一致（2026-11-30 起链在录制时折叠，天然精确、无 Remove/duplicate）；cancel 是边界（当时的 CreateMany group 也是，已随 API 删除）。不满足时仍走原 per-entity dedup/materialize。`Homogeneous_pending_run_skips_cancelled_entity_in_the_middle` 覆盖中间取消。

该优化当时不能把普通 run 改写成 bulk allocation：`AllocateRows(runCount)` 与连续 `AllocateRows(1)` 在 flat→chunked 阈值附近可能形成不同、可由 `ChunkView` 观察的 segment 布局。（2026-11-30 起 flat 恒不超过一段，这一差异已在存储层消除，见 `kb-chunk-storage.md`；run 仍逐实体分配。）World 因此只提供 internal raw-at-columns 写入入口，每个 entity 仍独立执行 `PlaceEntityInArchetype` 与 `AllocateRows(1)`。对应回归用 257 个 8 KiB component 跨过 flat→chunked 阈值，把 homogeneous pending Create 与同配置 direct Create 的 chunk/entity/component 布局逐段比较。

失败 probe 也必须有界。首版对 duplicate schema 每批重复扫描，`create-duplicates` 中位回退约 16%；只抑制 invalid schema 后，相同 arity 但 schema 交替仍回退 11.0%（0/7）。最终只用 consume-pass local `blockedRawCount`：同 raw count 的完整 probe 一旦不能组成 run，后续 batch 暂走原路径；raw count 改变或 cancel 边界时重置。它只会保守错失优化，不增加持久状态，也不改变语义。

最终 Release、固定 `0x5555` affinity、AboveNormal、AB/BA 交错 7 对结果：

| workload | paired median B/A | 同方向 | 裁决 |
|---|---:|---:|---|
| `create-small4` | 127.622% | 7/7 | 目标路径成立 |
| `create-duplicates` | 100.738% | 5/7 | fallback 无回退 |
| temporary `create-alternating4` guard | 99.921% | 3/7 | 回退已消除，噪声内 |
| Hero Movement（单场景隔离） | 110.033% | 7/7 | 真实链路成立 |
| Hero Attack（单场景隔离） | 106.181% | 7/7 | 无跨场景干扰后成立 |
| CommandBufferGame Combat（首场景隔离） | 105.576% | 7/7 | 混合游戏 workload 无回退 |

对照实验“只复用 dedup mask lanes”在 `create-small4` 为 99.51%、3/7，已丢弃；删除局部 bitset 工作不自动等于端到端收益。

2026-08-31 门禁参考值：Movement 1915.1 rounds/s、Attack 1168.8 rounds/s、heap stable，均通过 1642/997 阈值。该门禁只排除灾难性回退，不证明微优化成立。

### 2026-11-30 稳态 consume 路径对照（重构前基线）

**结论**：单机 `Submit` 很快。lockstep 每帧必走的两段却慢得多：编码（`SnapshotInto`）一段就要 1.6–1.9 个 Submit；Replay 的逐 op 解释器施加同样的帧，约慢 3–4 倍。把 Submit 改成“Replay 自己的 delta”整体会慢 4–5 倍，在 Replay 重写前否决。立即等待时，`SubmitAndSnapshotIntoAsync` 不比同步 `SnapshotInto + Submit` 快；它唯一的稳态价值是把编码移到后台线程，跟主线程的其他工作重叠。

方法：一次性 lab（未入库，计划并入 `CommandStream.Profile`）。同一 `CommandStream` 和 `FrameDelta` 每帧复用，计时区间 = record + consume。四种模式交错跑 9 轮、每轮 200 帧，取中位数，Release 构建。

| 模式 | 10k existing Set | 2k Create×4 组件 |
|---|---:|---:|
| `Submit()` | 66 µs (1.00×) | 131 µs (1.00×) |
| `SnapshotInto + Submit` | 171 µs (2.58×) | 375 µs (2.87×) |
| `SubmitAndSnapshotIntoAsync(...).Wait()` | 191 µs (2.88×) | 397 µs (3.04×) |
| `SnapshotInto + Clear + Replay`（deferred） | 339 µs (5.12×) | 538 µs (4.12×) |

冷启动对照（`MiniArch.Benchmarks throughput-cb`）每次迭代都新建 stream 和 World。在这个条件下 async 比 sync 快 20–36%（CreateHeavy）和 1–6%（其他场景）。原因是并行掉了新缓冲的增长成本，不能当稳态证据。

### 2026-11-30 第二轮简化 A/B

**结论**：没有回退。创建帧快 13–53%，编码（`SnapshotInto`）快 23–41%；纯 existing-entity Submit 路径持平（源码只少了一层 `_frozen.` 间接访问）。新的同步 `SnapshotInto + Submit` 比旧 async 路径还快。

方法：重构前二进制（base）与当前工作树（new）交错运行，Release，同一台机器。

`CommandStream.Profile`（每场景 5 轮，ticks/s 中位数；rec/sub/snap 为 µs/tick）：

| 场景 | base | new | Δ | rec b→n | sub b→n | snap b→n |
|---|---:|---:|---:|---|---|---|
| existing-set | 13471 | 13353 | −0.9%（噪声） | 44.2→43.1 | 30.4→31.0 | — |
| existing-set-multi | 9657 | 9436 | −2.3%（噪声，见下） | 43.1→42.8 | 60.6→63.2 | — |
| existing-add-remove | 3399 | 3381 | −0.5%（噪声） | 41.4→40.6 | 252.3→254.2 | — |
| create-small4 | 23104 | 26242 | **+13.6%** | 20.7→16.3 | 22.6→21.6 | — |
| create-duplicates | 19291 | 29437 | **+52.6%** | 20.8→15.5 | 30.8→18.4 | — |
| create-destroy | 34793 | 39329 | **+13.0%** | 12.7→10.3 | 15.8→15.2 | — |
| snapshot-only | 65185 | 81000 | **+24.3%** | 4.1→4.1 | — | 11.1→8.1 |

existing-set-multi 的 5 轮差异不显著（Mann-Whitney U=8，n=5/5 的临界值为 2）；追加 10 轮交错后中位数 new 9405 / base 9382，持平。

`HeroComing.Perf --check-baseline`（3 轮中位数）：Movement 2378→2390、Attack 1325→1347 rounds/s，持平。

稳态 consume lab（上一节的同一 lab，2 轮均值，µs/frame）：

| 模式 | 10k existing Set（base→new） | 2k Create×4（base→new） |
|---|---:|---:|
| `Submit()` | 69→64 | 133→131 |
| `SnapshotInto + Submit` | 176→146（−17%） | 385→280（−27%） |
| 其中编码段（减去 Submit） | 107→83（−23%） | 253→149（−41%） |
| `SnapshotInto + Clear + Replay`（deferred） | 333→301（−10%） | 552→447（−19%） |
| 旧 `SubmitAndSnapshotIntoAsync(...).Wait()` | 194（已删除） | 407（已删除） |

Replay 仍比 Submit 慢 3.4–4.7 倍，这是第二步（Replay 复用 Submit 的批量 apply）的依据，见 `kb-design-rationale.md` §4。

### 2026-11-30 接收路径分段测量（第二轮简化之后）

**结论**：Replay 慢的大头是**解码**，不是 apply。10k Set 帧 Replay 208 µs，其中光解码扫描就约 130 µs（13 ns/op），apply 约 78 µs，而 Submit 的 apply 是 26 µs。`FrameDelta.Validate` 比 Replay 还慢（Set 帧 504 µs），创建帧每次还分配约 958 KB。Set 行位置缓存值得保留：关掉后 existing-set 的 Submit 从 31 µs 变成 48 µs（+55%），existing-set-multi 从 65.5 µs 变成 74 µs（+13%）。

方法：一次性 lab（未入库）。real-id stream 加一个初始状态相同的镜像 World，同一个 `FrameDelta` 每帧复用，每段单独计时：record、`SnapshotInto`、`Submit`、`Deserialize`（拷贝 + 解码扫描）、`Validate`、镜像 `Replay`。Release，9 轮×200 帧取中位数，最后核对两个 World 的 CanonicalChecksum 一致。缓存对照是临时用环境变量让 `CanReuseSetLocationCache()` 返回 false，同一二进制交错 4 轮，测完已还原源码。

| µs/帧 | 10k existing Set | 2k Create×4 组件 | 10k Add/Remove 交替 |
|---|---:|---:|---:|
| record | 41 | 83 | 45 |
| `SnapshotInto` | 79 | 162 | 73 |
| `Submit` | 26.5 | 58 | 260 |
| `Deserialize`（拷贝 + 解码扫描） | 143 | 92 | 128 |
| `Validate` | 504 | 544（分配约 958 KB） | 404 |
| 镜像 `Replay` | 208 | 228 | 381 |

结构性操作（Add/Remove 迁移行）的帧里，World 侧搬行成本占主导，Replay 只比 Submit 慢 1.47 倍；纯 Set 帧慢 7.9 倍，创建帧慢 3.9 倍。改进候选与约束见 `kb-design-rationale.md` §4。

### 2026-12-01 解码器 / 编码器 / Validate / Clone 重写之后

**结论**：解码扫描快约 3.5 倍，`Validate` 快 3–5.5 倍且稳态 0 B，Replay 耗时降 16–44%，`SnapshotInto` 持平略快。当时剩下的大头是 Replay 的逐 op apply（10k Set 帧 Replay 约 110 µs，Submit 约 26.5 µs）；同日随后的 ReplayCore 重排把它再降一半多，见下一段。wire 字节、异常类型和消息都不变：byte oracle 4800 帧 0 差异。

方法：同 11-30 的一次性分段 lab，新旧两个二进制（main 与工作树）交错跑，`SKIPVALIDATE` 环境变量单独量 Replay。Release，µs/帧，main → 新：

| µs/帧 | 10k existing Set | 2k Create×4 组件 | 10k Add/Remove 交替 |
|---|---:|---:|---:|
| `Deserialize`（拷贝 + 解码扫描） | 142 → 40 | 92 → 26 | 129 → 37 |
| `Validate` | 482 → 87 | 508 → 168（958 KB → 0 B） | 392 → 97 |
| 镜像 `Replay` | ~195 → ~110 | ~224 → ~175 | ~360 → ~288 |
| `SnapshotInto` | 76.5 → 73.5 | 147 → 147.6 | 70 → 71 |

Create×2 组件 Replay 175 → 135，Create×6 组件 268 → 224。Hero 门禁与 main 交错各跑 3 轮，持平：Movement 中位数 2479 vs 2481，Attack 中位数 1411 vs 1411 rounds/s。

改了什么：

- **解码器**（`FrameDelta.OpDecoder`）：游标用局部 `pos`；varint 在剩余 ≥5 字节时走展开的 ≤4 字节快路径，否则进 `static ReadVarintSlow(buf, end, pos)`，按值收 `pos`、把新 `pos` 和值打包成 `ulong` 返回；所有 throw 移到 helper，消息逐字保留。`Deserialize` 的计数扫描移出 `try`（`CountOperations`）。
- **编码器**：`BeginOperation` 与 `WriteVarintAt` 有内联快路径。Add/Set 合并为一个 `AddComponentData(kind, ...)`，Remove、Entity 类 op、Create 的写入器标 `NoInlining`，让 typed `EmitToDelta<T>` 只有一个内联点（原因见坑点）。
- **Validate**：4 个 `HashSet<Entity>` 改为 `[ThreadStatic]` 租借（超过 16k 条目就丢弃不缓存）。Add/Set/Remove 热路径内联，只有实体有生命周期状态或是 placeholder 时才查集合。组件大小查 `ComponentSizeCache.TryGetSize(id)` 的按 id 数组。Create 的组件去重 ≤32 个用 `stackalloc` 线性查。
- **Clone**：删除 `ComponentMerger`，改为先把 archetype 组件拷进 clone 的 pending 链，再让每个 store 的 `OverlayEntityEntries` 把本帧对 source 的 Add/Set/Remove 直接叠到链上，最后对整条链做一次 placeholder 标记。不再租池数组，也不再用 try/finally。

试过但没收益、已还原的：

- `MoveNext` 不内联。
- `ReplayCreateOpCore` 里拷一份局部 decoder（变慢）。
- varint 只内联 1 字节（变慢）。
- 拆分 pooled create 路径（变慢）。
- Replay 对连续 Set run 缓存列查找（110.6 / 149.1 / 103.7 vs 109.3 / 108.7 / 107.3 µs，无收益）。**被下一段推翻**：当时瓶颈是栈上的 decoder，掩盖了它；循环重排后同一缓存快 15%。

### 2026-12-01 ReplayCore 重排（同日续）

**结论**：Replay 比 main 快 53–60%（Add/Remove 帧 13%），Set 帧与 Submit 的差距从约 7 倍缩到约 3 倍。剩下的主要是解码本身（同循环、不做施加的 decode-only 直接测量约 45 µs，即每个 Set op 约 4.5 ns，由 wire 格式的 varint 决定），施加约 23 µs（见下一节）。两遍式批量 Replay（先把连续 Set 解码进 run 缓冲，再批量施加）实测**更慢** 43–56%，不做：单遍循环里乱序执行本来就让 op i 的施加和 op i+1 的解码重叠，拆成两遍只多出存储与回读。同时修了一个早已存在的越界读（`kb-code-review-findings.md` “2026-12-01 Replay 组件拷贝读过 delta 末尾”）。

方法：同上的分段 lab，`SKIPVALIDATE`，每个场景单独一个进程（Dynamic PGO 会按先到的场景塑形 `ReplayCore`，多场景同进程会互相污染），与 main 交错 5 轮。本机有周期性噪声尖峰，取中位数并参考最小值。µs/帧，main → 新：

| 镜像 `Replay` | main | 新 | Submit（新） |
|---|---:|---:|---:|
| 10k existing Set | ~190 | ~75–86 | 25.5 |
| 2k Create×2 组件 | ~175 | ~80 | — |
| 2k Create×4 组件 | ~213 | ~96 | 55 |
| 2k Create×6 组件 | 258 | 121 | 78 |
| 10k Add/Remove 交替 | 344 | 299 | ~250 |

Submit 的创建帧也略快（Create×4 62.6 → 55.1，Create×6 82.7 → 78.1），因为它和 Replay 共用 `WriteComponentRaw`。

改了什么：

- **热循环**：只有 Set、Add 在循环里解码，Create 拿 decoder 的拷贝去不内联的 `ReplayCreateOpResolved`，Reserve/Release/Remove/Destroy 进不内联的 `ReplayEntityOp(kind, entity, comp, mapLen)`，返回新的 `mapLen`。placeholder 解析对 Reserve 以外的所有 kind 提到循环顶部（原来每个分支也是先解析）。placeholder map 数组在 replay 期间就放在 `_replayPlaceholderMap` 字段里，`_replayMapCount` 仍只在成功结束时发布。原来的 `ReplayCore` 在 Tier1 内联了 117 个方法（约 10 KB、936 字节栈帧），把 decoder 以 `ref` 传给 Create helper 又让 decoder 全部字段留在栈上，每个 op 都在存储转发链上等待。
- **Set**：整次 replay 缓存 `(原型, 组件类型) → 列、元素大小、是否含 Entity 字段`，原地写入；`ApplyRawSet` 删除。
- **Add**：`ApplyRawAdd` 标 `NoInlining`（原因见坑点）。
- **Create**：`OpDecoder.ReadCreateComponents` 用局部游标一次解完组件头；wire 类型列表等于上一个 Create 原型的 signature 时直接复用该原型，列号就是序号（当时为单槽 `_lastReplayCreateArchetype`，2026-12-02 改为 4 槽 `_replayCreateArchetypes`，见“第三轮”）。
- **共用**：`Archetype.WriteComponentRaw` 改用已有的 `CopySmall`（1/2/4/8/12/16 字节一两条 mov，其余 `CopyBlock`），去掉每个组件一次的 memcpy helper 调用；当时 `TryRemoveFromFreeList` 先查尾部（已由 `TryTakeFreeId` 替代）。

试过但没收益、已还原的：

- Create 暂存区改定长 `stackalloc` + `[SkipLocalsInit]`：持平。
- 用 `Span.SequenceEqual` 一次比较 Create 的声明尺寸与列尺寸，代替逐组件越界检查：短 span 的调用开销更大（create6 121 → 126）。逐组件检查在 create6 上约 5%，为内存安全接受。
- 两遍式 Set run：连续 Set 先解码进 256 项 run 缓冲（三个 `stackalloc` span，或一个 `{Entity, Comp, Offset}` 结构体数组），遇到非 Set op、缓冲满或 delta 结束时由不内联的 `ApplySetRun` 统一施加（同样的列缓存与越界检查）。与已提交版本交错 9 轮：10k Set 帧 125.7 / 113.1 vs 80.4 / 78.8 µs（慢 43–56%），Add/Remove 与 Create 帧也慢 5–8%（每个非 Set op 多一次 flush 判断）。

验证：byte oracle 4800 帧 0 差异；Release 1063 + 2、Debug 1076 测试通过；soak、lockstep soak（含 determinism）、BulletLockstep slice 2–9 通过；对抗审阅 4 个维度 0 条发现；Hero 门禁与 main 交错 3 轮，Movement 中位数 2523 vs 2409、Attack 1419 vs 1404 rounds/s，无回退。

### 2026-12-01 施加半边直接测量与 Set 基址提升（同日续二）

**结论**：Set 帧 Replay 的两半都已直接测过：解码 ~45 µs（decode-only，同一循环、不做施加），施加 ~23 µs（Replay − decode-only）。施加里大头原先是每个 op 重算列地址；把列基址按原型提出来后，Set Replay 快约 8%（9 轮中位数 72.4 → 66.7 µs，最小值 71.5 → 61.0 µs）。解码部分由 wire 格式决定（每个 Set op 4 个 varint），在不改 wire 的前提下没有可测的剩余收益，所以 Set 路径到此为止。

方法：seglab 里的一次性 decode-only 循环（与 `ReplayCore` 同样的 `MoveNext` + 载荷读取，不施加），需要临时让 seglab 能访问 internal 的 `GetDecoder`（测完还原）。Release，每个场景单独进程，与已提交版本交错。

| 实验 | 结果 | 判断 |
|---|---|---|
| 去掉列写入（只保留记录查找） | Replay 少 20–27 µs | 施加的大头是写列，不是查记录 |
| Set 基址提升（每个原型算一次列基址，非 Set op 清空） | Set 9 轮中位数 72.4 → 66.7 µs；create 与 Add/Remove 在噪声内 | 保留 |
| 8 字节 Set 直接写（绕过 `CopySmall` 的 switch） | 无可测差别 | 不做 |
| 去掉 varint 快路径的数组边界检查 | decode-only 45 → 45 µs，Replay 68 → 69 µs | 不做：边界检查不是成本，且 `_end ≤ _buffer.Length` 是 wire 输入的安全前提 |
| 两遍式批量 Set（上节） | 慢 43–56% | 不做 |

基址提升的安全条件：`GrowFlat` 会换掉 `_data` 和列偏移，所以缓存的基址只在下一个非 Set op 之前有效。实现上每个非 Set op 都先清空 `setArch`。去掉这一行后，`Replay_set_after_archetype_growth_writes_to_current_storage` 得到 X=128 而不是 2001（陈旧写入丢失）。

创建路径：基址提升后 create 与 create6 相对之前各约 +1%，在噪声内，记为持平。

Set Replay 与 Submit 的差距因此可以分解：解码 ~45 µs（wire 决定）+ 施加 ~23 µs（接近 Submit 整体的 25.5 µs）。要再压解码只能改 wire 格式，超出本页的约束。

### 2026-12-01 编码侧（SnapshotInto）与五文件清理（同日续三）

**结论**：Replay 改完后，lockstep 每帧最贵的一段变成了编码。10k Set 帧 `SnapshotInto` 70 µs，Replay 64 µs；2k Create×6 帧编码 247 µs，是 Replay（121 µs）的 2 倍。编码慢的主因是 `EmitCreate` 的临时结构体：`RawComponentValue` 带一个永远等于 `_batchBuf` 的 `byte[]`，每个组件写进 scratch 数组都走 GC write barrier，插入排序搬移时也一样。改成不带引用的 `ComponentSlice(Type, Offset, Size)`、数据缓冲单独传给 `AddCreate` 后，创建帧编码快 42–60%。Set 帧编码快约 4%。wire 字节不变。

方法：seglab，Release，每个场景单独进程，与已提交版本（`836370e`）交错 5–9 轮取中位数，CanonicalChecksum 核对镜像一致。

| 改动 | create（2k×4） | create6（2k×6） | set（10k） | 判断 |
|---|---|---|---|---|
| 基线 `836370e` | 157 µs | 258 µs | 72 µs | |
| `ComponentSlice` 去掉 `byte[]` | 102 | 144 | 持平 | 保留：去掉一个冗余表示，同时去掉 write barrier |
| 从链尾倒填 scratch（链是 newest first，倒填即插入顺序；按 type id 顺序 Add 时排序不再搬移） | 92 | 141 | 持平 | 保留 |
| `AddCreate` 载荷用 `Archetype.CopySmall`（两侧 span 先切片做边界检查） | 88 | 125 | 持平 | 保留：每个组件省一次 `Buffer.Memmove` 调用 |
| varint 写入器改成静态、收局部 `buf`（原来每写一个字节后都要重新读 `_buffer` 字段） | 91 | 111 | 72 → 69 | 保留：9 轮分布整体下移；写入器成纯函数 |

另一次交错测量（机器较忙）同向：create 185 → 103，create6 311 → 123，set 74.5 → 70.2；record 与 Submit 在噪声内。

同批清理（独立只读审阅给出、主线程逐条核实）：修掉 2 个真 bug（DEBUG epoch 与 `_submitEpoch` 同步，见 `kb-code-review-findings.md`）；删除 `Validate` 里从未被读到的 set-location 缓存写入（`PreflightSetOnly` 与 `useSetLocationCache` 参数）、`CommandTypeInfo<T>`（与 `Component<T>.ComponentType` 重复）、`AppendRemove`（`Append(entity, default, KindRemove)`）、两份相同的 tracked-slot 链遍历（合并为 `ResolveSlots`，Replay 侧经 `World.ReplayPlaceholderMap`）、placeholder 查找里多余的 `_batchCanceled` 检查（合并为 `TryGetDeferredBatch`）、`ResolveArchetype` 里不可达的零掩码分支、`AlignCancelledBatchFreeListOrder` 里重写一遍的版本回绕规则（改用 `World.NextEntityVersion`）、死 `using` 与过时注释。`ApplySetOnly`/`ApplySetOnlyUncached` 也删了：`ApplyToWorld` 按 set-location 缓存种类分派，没有缓存的 store（Set-only 的也一样）都走 `ApplyMixed`。它的 Set 分支与原 uncached 循环逐行相同，只多一个可完美预测的 Kind 判断；setmix（10k Set + 1k Add/Remove 另一类型）Submit 89.3 → 86.4 µs，Hero Attack 无差别。

**Hero 门禁上的内联预算回退（已修，留约 1% 残差）**：第一版清理把 placeholder 查找抽成 `AggressiveInlining` 的 `TryGetDeferredBatch`，再由 `TryGetPendingBatch` 调用。Hero Attack 因此稳定慢约 4%（11 轮里 10 轮更低）。seglab 看不出来：采样 trace 显示多出来的时间在 Hero 自己的 `CreateAttackRequests`，JIT 汇编显示该方法内联预算耗尽，第 5 个 `Add<T>` 变成“半内联”（`Add` 本体内联了，里面的 `TryGetPendingBatch`、`WritePendingComponent` 却成了 call），比 HEAD 的整体 call 还慢。把 `TryGetDeferredBatch` 标 `NoInlining` 后恢复 HEAD 的形态（real-id stream 永远走不到它）。之后 18 轮 Attack-only 交错与 HEAD 相差约 −1.3%，正负都有，在这台机器 ±3–5% 的漂移内。试过但更差的：`Create()` 标 `NoInlining`（1267 vs 1284）、把 `_lastCreated` 以外的整个查找移出内联（1262 vs 1271，已存在实体的 Add 多一次 call）；把 `CreateImpl` 删掉的那行加回去（仅诊断）也不改变结果。

验证：byte oracle 4800 帧 0 差异；Release 1067、Debug 1080 测试通过（含 3 个新 `BUG_`），0 警告；soak（seed 111 2 万帧、sweep 20、determinism）、lockstep soak（seed 111 1 万帧、sweep 10、determinism）、BulletLockstep slice 2–9 通过；官方 Hero 门禁与 `836370e` 交错 3 轮，Attack 中位数 1302 vs 1270、Movement 2262 vs 2288 rounds/s（本批首轮 2030 为离群），均远高于阈值。

### 2026-12-01 Submit 物化：按边拷贝行 + MRU 物化计划（同日续四）

结论：Hero Attack 的 CPU 采样里 `CommandStream.Submit` 约占 45%，热点是结构迁移的逐列拷贝与 pending 实体物化。两处都改成“先解析一次、热循环只做拷贝”，Hero Attack-only 交错 10 轮中位数 1312（`1348072`）→ 1449 rounds/s（约 +10%），create 类帧 Submit 快 21–55%，最坏情况（形状数多于计划数）也快 20%。源码净减 104 行。

方法：seglab（Release，每场景单独进程，交错 7 轮取 Submit 中位数，CanonicalChecksum 核对镜像）；Hero 用只跑 Attack 的副本交错 A/B；JIT 形态用 `DOTNET_JitDisasm` 看 call 列表。

**1. 结构迁移按边拷贝（`Archetype.CopyRowAcrossEdge` 取代 `CopySharedComponentsFrom`）**。旧实现对目标的每一列都按类型去源原型查列号（`TryGetComponentIndex`）。两侧列都按签名排序，单组件边上两签名只差一个类型，所以多出那一列之前列号相同、之后差 1。`MoveEntity` 现在收调用方已经查到的列号（Add 取目标的、Remove 取源的），逐列拷贝不再查找。结构变更帧（addremove、addtag8）Submit 快 12–15%，Hero Attack +3.4%（1312 → 1357）。

**2. MRU 物化计划（取代 homogeneous run 探测）**。旧路径只对“连续 ≥2 个同形状”的 run 复用类型/原型/列号，交替形状（createmix）一律逐实体重建 mask、查原型、按类型查列。现在 4 个计划按最近使用排序，键是链上类型的**精确序列**，值是原型与每个节点的列号；命中时只剩 `PlaceEntityInArchetype` + 按列写入。

| 场景（2k 新实体/帧） | 旧（仅按边拷贝） | 计划缓存 | 变化 |
|---|---:|---:|---:|
| create2（2 组件） | 42.8 µs | 33.6 | −21% |
| create（4 组件） | 58.4 | 43.9 | −25% |
| create6（6 组件） | 83.2 | 55.5 | −33% |
| createmix（3/6 组件交替） | 117.3 | 53.1 | −55% |
| createrr（6 种形状轮换，每个 batch 都未命中） | 125.7 | 101.0 | −20% |

实测中修正的三处：

- 第一版把计划查找与重建都放进内联路径，create2 反而慢 12%（45.8 → 51.3）：`MaterializePendingBatches` 的 Tier1 代码 6477 字节，内联预算耗尽，`WriteComponentRaw` 里的 `GetColumnRef`/`CopySmall` 变成 call。现在只有“命中最前面的计划”留在内联路径，查找/淘汰/重建放进 `NoInlining` 的 `FindOrBuildMaterializePlan`，Tier1 降到约 1.9 KB，热循环只剩冷路径的 call。
- CommandStream 自己的 mask cache（8 槽 + last，`ResolveArchetype`）删除：它只剩计划未命中这一个调用方，而 8 槽线性比较 64 字节 mask 比 World 的 `_archetypeByMask` 字典还慢（createrr：保留 127.2 µs，删除 101.0 µs）。
- 计划数组只增不减（只比较前 `Count` 项），否则形状轮换且组件数不同时每个 batch 都分配；重建开头先把 `Count` 置为 -1，原型查找抛异常时不会留下“新类型 + 旧原型/列号”的计划。

行为不变：行分配与写入仍按 batch 顺序、每实体一次 `AllocateRows(1)`，原型创建顺序不变，所以 Submit 与 Replay 的行布局一致（byte oracle、soak/lockstep determinism）。

验证：byte oracle 4800 帧 0 差异；Release 1070、Debug 1083 测试通过，0 警告；soak（seed 111 2 万帧、sweep 20、determinism）、lockstep soak（seed 111 1 万帧、sweep 10、determinism）、BulletLockstep slice 2–9 通过；官方 Hero 门禁与 `1348072` 交错 4 轮，Attack 中位数 1502 vs 1376、Movement 2596 vs 2431 rounds/s，均远高于阈值。

### 2026-12-02 Submit 热点第二轮（分支 `perf/submit-hotspots`）

结论：重新对当前 main 做 Hero Attack 采样（Submit 约 39%），逐个处理排在前面的热点。保留五项，Hero Attack-only 交错中位数从 1469（main）累计到约 1646 rounds/s（每项单独 A/B 见下）。剩下的 Submit 成本主要是 archetype 存储按行拷贝的数据量：结构迁移拷两行、物化写一行，试过的绕开办法都持平或更慢。

起点采样（独占时间）：`ApplyMixed`（`Validated` 标记 Add）13.8%、`MaterializePendingBatches` 10.7%、`CommandStream.Add` 9.3%（没有内联进 Hero 调用方）、`FindBatchComponent` 5.4%、`Archetype.RemoveAt` 5.2%、`ApplyPrepared` 2.8%、计划未命中路径 2.5%。

保留的改动：

| 改动 | 测量 | 说明 |
|---|---|---|
| 每个 batch 一个 64 位类型位图（type id % 64），位为 0 时 Add 不走链 | Hero 1469 → 1548（10/10 轮更高）；`Add` 独占 9.3% → 1.3%，`FindBatchComponent` 消失 | Hero 的攻击请求一次连 Add 10 个和 7 个组件，旧代码每次 Add 都从链头走到尾（约 45 + 21 次比较），而几乎都是新类型。位图只在节点追加时置位、Remove 不清（只会误判为“可能存在”，退回走链） |
| 计划查找内联扫描 4 个槽、命中不重排，未命中轮转重建 | createmix Submit 57.3 → 48.3 µs，其余持平 | 两种形状交替时，MRU 版本每个 batch 都要调一次不内联的查找并把计划挪到最前（采样里的 2.5%） |
| `CopyRowAcrossEdge` 合成一个循环，删掉 `CopyComponent` | addtag8 Submit 506 → 459 µs（Replay 同路径也快）；`ApplyMixed` Tier1 5987 → 5400 字节 | 三个循环各有一个 `CopyComponent` 内联点，其中一个变成了 call |
| Submit 的 Destroy 改用 `World.DestroyEachIfAlive`：逐个 swap-remove 只动 entity 列和 record，被搬动行的组件字节最后从它最初所在的行拷一次，后来也被删的不拷 | Hero 1542 → 1572（8/10）；`RemoveAt` 7.1% → 4.2% | 结果与逐个 `DestroyIfAlive` 完全相同（存活行布局、空闲列表顺序）：字节只会从末行往下搬，所以源行一直在 archetype 最终计数之上、调用中不会被写。只有死区字节不同，checksum 与快照只读计数以内的行。8 个及以下仍逐个删，不分配按槽位的标记数组 |
| pending batch 的 5 个并行数组（实体、取消、链头、计数、类型位）合成一个 `Batch` 结构体数组 | 录制 create6 118.7 → 104.5、createmix 120 → 107、create2 46 → 40 µs；Hero 1618 → 1646（11/12） | 一个 batch 一个表示：一次增长、一次边界检查、一条缓存行 |

测过但否决的（都已还原）：

- **Submit 直接用 `World.Destroy(span)`**：一轮 +3.6%，但部分清空时存活行顺序与逐个删除不同，Replay 必须同步改，坏 wire 上已施加的范围也会变。推迟拷贝拿到同样的收益而布局不变。
- **物化合成一遍**（计划 archetype 有空闲行时边核对边写，全部匹配才认领）：createmix 50.8 → 53.8、create2 44.6 → 47.9、createrr 100 → 110 µs，Hero −1.4%。诊断上限：直接跳过核对能省建实体帧 Submit 的 10–20%，但交错的写入和判断抵掉了。
- **全 Add store 推迟补洞**（结构迁移版的推迟拷贝，带读重定向与 `finally` 补拷）：Hero 1489 vs 1484，addremove +6%、addtag8 −2%。省下的补洞拷贝被每个实体的标记查找与登记抵消。按调用者拆分，迁移路径的 `RemoveAt` 占 gate trace 4.55%，这是它的上限。
- **`Archetype.AddEntity` 内联 flat 快路径**（跳过 `AllocateRows` 调用）：Hero 1643 vs 1640，seglab 在噪声内。

收尾采样：`ApplyMixed` 15.7%、`MaterializePendingBatches` 14.2%、迁移的 `RemoveAt` 4.8%、`DestroyEachIfAlive` 2.8%，录制 `Add` 约 1–2%。gate trace 里的 `Buffer._ZeroMemory`（2.1%）全部来自 Hero 自己的 `ModifierApplySystem`。

验证：byte oracle 0 差异；Release 1074、Debug 1087 测试通过；soak（seed 111、sweep 20、determinism）、lockstep soak（seed 111、sweep 10、determinism）、BulletLockstep slice 2–9 通过；官方 Hero 门禁与 main 交错 7 轮，Attack 中位数 1716 vs 1519、Movement 2757 vs 2628 rounds/s，内存稳定。

### 2026-12-02 第三轮：全库调研后的候选（分支 `perf/submit-hotspots`）

结论：机器跑测试时派 3 个只读子 agent 分别调研读路径、回滚/Replay、World 结构操作，各给出 ≤6 个候选；回来后逐个实测。保留 5 项，其余持平或收益太小于复杂度，已还原。之后剩下的热点都是行数据拷贝本身或 Hero 自己的系统代码（见上一节收尾采样），再往下没有找到值得的改动。

测量说明：本机有后台进程间歇抢 CPU，单轮会出现 1000 以下的 Hero 数或 seglab 某段突然 +50%。判读时把同一进程里不受改动影响的段（seglab 的 record 列）当噪声对照，对照段偏离就整轮重跑。

保留的改动：

| 改动 | 测量 | 说明 |
|---|---|---|
| `CopyRowAcrossEdge` 每行只解析一次 chunk 基址（`GetRowChunkData`），并标 `AggressiveInlining` | seglab addtag8 Submit 488 → 424 µs（−13%）、addremove 244 → 237（−3%），Replay 持平；Hero Attack 1697 → 1738（12/12 轮更高）、Movement 2726 → 2760（8/8） | 原来每列两次 `GetColumnRef`，各自判断 flat/chunked 并重读字段。不加 `AggressiveInlining` 时方法变大、不再内联进 `ApplyMixed`，3 列的 addremove 反而慢 7%（坑点见 `kb-core-ecs.md`） |
| `KillEntityRecords` 把 records / free ids / free count 读进局部变量；`Destroy(span)` 的 ≤8 小批量直接 `DestroyIfAlive` | `DestroyMany.Perf` batch：`Destroy(query)` 1 原型 59.5 → 53.8 µs、16 原型 64.2 → 57.5（3/3 轮），full dense 583 → 572；小批量在噪声内 | record 写经 byref，JIT 每个实体都重读字段并把 `_freeIdCount` 存回内存。小批量那项是简化：原来 `IsAlive` + `Destroy` 查两次 |
| Replay Create 的原型缓存从单槽改为 4 槽按序内联扫描、未命中轮转替换（未命中路径 `NoInlining`） | createmix Replay 155 → 109 µs（−30%），create2 −5%；createrr（6 种形状多于 4 槽）持平；单形状 create6/create 0 到 +3%（噪声边缘，换成 `SequenceEqual` 比较也一样） | 和 Submit 物化计划同一思路。命中只省 mask 构建与字典查找，原型创建顺序与行分配不变；列写入仍内联（JitDisasm 确认只剩未命中路径一个 call） |
| `FrameDelta.Validate` 的 Add/Set 热路径：`hasEntityState` 用局部变量，连续相同 (type, size) 只查一次大小表和 Entity 字段偏移 | set 86 → 58 µs、setmix 104 → 67、addremove 101 → 63（−31..37%） | 原来每个 op 读 3 个 HashSet 的 Count、查一次大小表和 `GetOffsets`。第一版在 Create 后用 `sets.HasEntityState` 刷新，建实体帧慢 5%；改为直接置 true（这些 op 一旦通过必然留下一项）后持平 |
| `Validate` 的 4 个 `HashSet<Entity>`（Reserved/Terminal/Created/Destroyed）合成一张 `Dictionary<Entity, byte>` 状态表 + `ReservedCount` | create6 Validate 214 → 166 µs（−22%）、create2 136 → 96（−29%）、createmix 183 → 137（−25%）；Set 帧持平；稳态仍 0 B | 每个新建实体从 5 次哈希操作降到 2 次。Created ⊂ Terminal 的重复表示一并删掉；报错先后与消息不变（非 bug 论证见 `kb-code-review-findings.md`） |

测过但否决的（都已还原）：

- **物化写入按行解析一次 chunk**（同 `CopyRowAcrossEdge` 的做法）：create6 Submit −5%、createmix −4%，create/create2 持平，Hero 1717 vs 1718。只对建实体帧有小收益，还要把单元寻址搬进 CommandStream。
- **`Entity` 手写 `Equals` 并强制内联**：Hero 的大系统方法（7–8 KB 机器码）里 `Entity.Equals` 是 call，`TryGetPendingBatch` 的 `entity == _lastCreated` 每条录制命令都走一次；但手写版加 `AggressiveInlining` 后仍是 call（内联预算或局部变量上限已耗尽），它也不在采样前列。
- **`QueryCache.EnsureRefreshed` 移出内联**（为 Hero 系统腾预算）：Hero 1730 vs 1725。
- **Add 命中边缓存时跳过“已有该组件”检查 + 目标列用 `GetComponentIndexFast`**：addremove 224 vs 225、addtag8 385 vs 384 µs。
- **`ComponentBucketQuery` 扫描循环以 span 长度为上界**：`ComponentBucketIndex.Perf` 持平。

评估后没做的（理由）：

- `World.TryGet` 标 `AggressiveInlining`：disasm 确认它在 Hero `FrameView.Get` 里是 call，但 `TryGet` 独占只有 0.24%，上限约 0.5%，低于 Hero 噪声。
- Replay 的 placeholder Reserve 去掉 1 元素 `Fill`：只有 deferred 流走这条路，64 个 create 的帧约省 150 ns，没有 harness 测得出来。
- Replay 的 Destroy 段改走 `DestroyEachIfAlive`：要在坏 wire 上保持“已施加到哪一步”与现在一致（try/finally flush、收集循环另放 `NoInlining` 方法），约 40 行；只有密集 Destroy 的镜像帧受益，Hero 不走 Replay。
- `Deserialize` 去掉结构预扫描：省 mirror 路径约 18%，但改变公开合同（坏结构在 `Deserialize` 就抛、`OperationCount` 语义），需要所有者裁决。
- 回滚快照 records 去掉 Archetype 引用或按结构版本跳过：Restore 时逐实体写引用（带写屏障）比现在一次 1.6 MB 拷贝贵；结构版本要在每条结构热路径加计数。
- `World.Create<T…>` 按行解析一次：与已否决的物化版本同形，收益会更小。
- `GetRecordFast` 的插值 throw 移出内联：disasm 显示 `ApplyMixed` 里已没有热的 call，预算不是瓶颈。

收敛证据（提交 `c724719` 之后）：

- Hero Attack 采样里库的前几项：`MaterializePendingBatches` 14.9%、`ApplyMixed<Validated>` 12.6%、迁移的 `RemoveAt` 4.9%、`DestroyEachIfAlive` 3.1%；其余前列是 Hero 自己的系统代码（`TranslateAttackPayload` 10.3%、请求生成 6.9% 等）。
- 临时计数（已还原）：Hero 每轮物化约 3000 个实体、20.5k 个组件，计划未命中每轮约 6 次。物化约占每轮 100 µs，折合每组件约 4.9 ns（含实体落位），与 seglab create6 整个 Submit 每组件约 4.6 ns 相当，所以没有 Hero 特有的额外开销，成本就是写入量。`ApplyMixed<Validated>` 同理：每轮约 3000 次给请求实体加 `Validated` 标记的迁移，每次拷两行。再降只能改设计（例如非结构性的标记），不属于库内微优化。
- seglab create6 采样：编码（`EmitPendingEntities` 15.9% + `AddCreate` 9.5%）与 Replay Create（`ReplayCreateOpResolved` 16.9%）各约四分之一。编码剩下的是每组件一次 12 字节 scratch 填充加已排序输入上的 n−1 次比较；要省掉填充得把 batch 链改成 oldest-first（加尾指针、计划匹配与物化顺序跟着变），再给 `AddCreate` 加一个直接走链的版本，估计编码 −10% 左右，复杂度不值，不做。

验证：byte oracle 0 差异；Release 1074 + 新增 2、Debug 1089 测试通过（一次整套 Debug 运行碰到已知间歇失败 `ParallelQueryAllocationTests` route 2，单类循环 15 次失败 1 次，`FreeListAndDestroyScratchTests` 30/30 通过）；新增 `Validate_rejects_a_size_mismatch_after_valid_ops_of_another_pair` 能杀掉“只按 type”或“只按 size”去重的变体；soak（seed 111、sweep 20、determinism）、lockstep soak（seed 111、sweep 10、determinism）、BulletLockstep slice 2–9 通过；官方 Hero 门禁与 main 交错 4 轮，Attack 中位数约 1788 vs 1567（new 第 1 轮 1403 为噪声）、Movement 2843 vs 2675 rounds/s，内存稳定。

### 2026-12-05 可读性清理（分支 `refactor/hot-path-cleanup`）

结论：目标是“写法更干净、性能不降”。冷路径与死代码清理保留（A/B 在噪声内），其中 `GetOrCreateArchetype` 内部推算 mask 一项变慢、已还原；`ReplayCore` 的四种可读性重构全部变慢，已还原，这个循环保持原样；三个热路径简化 C1–C3 既删代码又更快（建实体帧 Submit/Replay −3..8%），全部保留。`src/` 净减 223 行（+197 / −420）。

测量方法（本轮起的做法）：本机常有其它进程抢 CPU，不固定核时中位数会偏高约 30%。每个变体单独构建一份 seglab/herolab，交错运行、每轮轮换顺序、每个场景一个进程，并用 `cmd /c start /B /WAIT /AFFINITY 5500 /ABOVENORMAL` 固定在 4 个物理核上；报告 最小/次小/中位数（噪声只会加时间，低端可比）。A/A（同一 HEAD 构建两份）的差异约 1.5–3%，个别列（例如 addremove 的 Deserialize）单轮可达 6%，所以单列 < 3% 的差异按噪声处理，看多个场景的同一列是否同向。

保留的改动（无性能影响或在噪声内）：

| 改动 | 说明 |
|---|---|
| CommandStream 冷路径（批次 A） | 删除 `_trackedMaxSeq`/`_replayTrackedMaxSeq`，`ResolveTrackedSlots` 并入 `ResolveSlots`（遍历 tracked 表本身）；`_resolveMapPool` 的取还改为常驻 `_resolveMap`；`ResolveDeferredCreates` 去掉 3 处死写；`IsValidDeferredPlaceholder`、`PrepareComponentStoresForConsume`、`BuildMaterializePlan`、`ResetSetLocationCache` 并入唯一调用方；Set-location 缓存三个方法去掉恒等参数与不可达分支 |
| 死代码与重复（批次 B） | `MaskBuilder.TrySet/TrySetInLane` 及 3 个测试（调用方 `DeduplicateBatchChain` 已于 11-30 删除）；`FrameDelta` 的 `Grow` 并入 `EnsureOperationCapacity`（原来同一组预算检查做两遍）、`EnsureCapacity` 多余的 `Math.Min`、`Deserialize` 的临时变量、`SkipCreatePayload` 抛前的死写、三处相同的 destroyed-entity 抛出合成 `ThrowTargetsDestroyed`；Archetype 6 个方法级 `[SkipLocalsInit]`（类上已有） |
| DEBUG 结构变更 scope | `BeginStructChange/EndStructChange` 只包住不会抛的部分（`MoveEntity` 目标行建好后、`DestroySingle` 预留 free id 后、`CreateInArchetype` 取 id 后），删掉四处 `#if DEBUG try/finally` 与 `DestroyAliveEntity`；两方法是 `[Conditional("DEBUG")]`，Release 无 IL 差异 |

测过但否决的（都已还原，数字是 10k Set 帧 Replay 的最小值，µs）：

- `ReplayCore` 的 `mapLen` 局部改读字段 `_replayMapCount`：61.5 → 69.4（+13%）。
- 同上再把 placeholder 解析放进 `NoInlining`：Set 仍慢，deferred 建实体帧 +6%、带引用 +10%。
- 连续 Set 抽成 `[NoInlining] ReplaySetRun(ref OpDecoder, byte*)`（decoder 拷入拷出）：69.8（+13%），deferred 场景持平。
- 只把 `ResolveReplayEntity` 的插值 throw 移进 `[DoesNotReturn][NoInlining]` helper：64.7 vs 61.8（+5%），其余场景 ±1%。

- `GetOrCreateArchetype(types)` 内部用 `Signature.ComputeMask` 推算 mask（两个调用方各省 3 行）：createrr（6 种形状轮转，物化计划与 Replay 原型缓存全部未命中）Submit 98.0 → 102.9 µs（+5%）、Replay 137.7 → 141.4（+3%），三方复测（base / 批次 A / 批次 A+B）确认来自这一项。原写法在填类型的同一循环里建 mask，改后多一次调用、一遍循环和一个 64 字节结构返回。

结论：`ReplayCore` 处在一个脆弱的 JIT 局部最优点（循环状态全在寄存器里）。上面每一种“更好读”的写法都会让 JIT 把循环状态放到栈上或改变内联，改它之前先看 `DOTNET_JitDisasm`，并用固定核的 A/B 量 set/dcreate/dref 三个场景。

热路径候选（逐个叠加构建：bfix = 批次 A+B，c1 = bfix + C1，c2 = c1 + C2，c3 = c2 + C3；结果见下表）：

| 候选 | 改动 | 结果 |
|---|---|---|
| C1 | Replay Create 去掉只写的 `sizes` 暂存（Release 里只有一个 `Debug.Assert` 读它）和恒等于 `types.Length` 的 `compCount` 参数；`ReadCreateComponents` 只填类型与偏移 | Replay：create6 144.2 → 137.1 µs（相对 bfix −5%），create 110.7 → 109.6，createrr 148.3 → 142.8；其余列持平 |
| C2 | `OpDecoder` 不再自己数 op：上限只在 `Deserialize` 的 `CountOperations` 查一次（writer 本来就拒绝超额）；`ReadBytes` 去掉 0 长度提前返回（无符号比较已覆盖） | Replay：create 109.6 → 104.0（−5%）、create6 137.1 → 130.1（−5%）、dcreate 112.0 → 111.4；Set/addremove/Deserialize 持平。decoder 少一个字段、`MoveNext` 少一次自增比较 |
| C3 | `_pendingBatch` 去掉 -1 哨兵：读侧 `TryGetPendingBatch` 本来就核对“batch 属于本帧、未取消、仍持有该实体”，于是 `Clear` 不再逐项写 -1（成功 Submit 时整个循环跳过），`ResolveDeferredCreates` 不再登记 real id，扩容改用 `ArrayGrowth.EnsureLength`；`Destroy` 把 `TryGetPendingBatch` 找到的 batch 直接交给 `CancelPendingEntity(entity, batchIdx)`，不再查第二遍 | Submit：create 45.1 → 42.6（−5%）、create6 59.1 → 56.3（−5%）、createrr 100.4 → 98.4、dcreate 114.6 → 112.7；Replay 持平。Hero 见下 |

Hero（HeroLab：Attack-only / Movement-only 10 s 副本，固定核，交错 8 轮，rounds/s 中位数）：Attack base 1540、c2 1560、c3 1567；Movement base 2510、c2 2384（3 轮约 1870 的离群，最高一轮 2670 是三者最高）、c3 2528。单轮波动大（最低到 1208 / 1788），没有回退迹象。

最终成对 A/B（base vs c3，交错 8 轮，含 Validate；最小值 µs）：create Submit 44.6 → 41.2（−8%）、Replay 111.5 → 103.0（−8%）；create6 Submit 56.3 → 52.9（−6%）、Replay 133.4 → 123.2（−8%）；createrr Submit 104.1 → 96.4（−7%）、Replay 149.7 → 141.1（−6%）；dcreate Submit 114.8 → 111.0、Replay 112.8 → 109.6（−3%）；setmix Validate 69.6 → 61.2（−12%）；set 各列持平。首轮里 dref 各列 +1..6%、addremove Deserialize +9%，按 10 轮单独复测：dref Submit 115.4 → 110.0（−5%），其余持平；addremove 各列在 ±4% 噪声带内（Replay 中位数 305.8 vs 308.6），隔离 C2 的 c1 → c2 Deserialize/Validate 持平，而完全不碰这两段的 C3 在同一轮里反而 +4%/+7%，可见这一场景这两列的噪声幅度。

验证：Release 1074（+ HeroPipeline 2）、Debug 1087（+ 2）测试通过（新增 `Existing_entity_inside_the_pending_id_range_is_not_a_pending_batch`，删除 3 个 `MaskBuilder_TrySet_*`）；byte oracle 4800 帧的 FrameDelta 字节与 source/shadow checksum 与 HEAD 逐帧相同；soak（seed 111、sweep 20、determinism）、lockstep soak（seed 111、sweep 10、determinism）、BulletLockstep slice 2–9 通过；官方 Hero 门禁与 HEAD 交错 5 轮（机器空闲时）全部 OK、内存稳定：Attack 中位数 1583 vs 1525 rounds/s（5 轮中 4 轮更高）、Movement 2510 vs 2451。

### 2026-12-13 CommandStream 重写与固定工作量 A/B

**相对 `444a4f2`，12 项吞吐比等权几何平均 +27.59%（耗时 −21.63%）。** 去掉 Clone 只剩 +18.48%，只看原有 7 项为 +14.55%，去掉 Clone 和三类型交错 Set 为 +13.96%。不能把总分当成每项、真实游戏帧或对 World 直写的提升。5 个 CommandStream 文件 2267 → 1968 行；含 `Archetype.Storage.cs` 共 6 个运行时文件净减 304 行。保留公开 API、wire 与 Replay 实现。

- Release，.NET SDK 8.0.428，Ryzen 7 5700X3D，亲和性 0x5500。固定同一 `CommandStream.Profile.dll`，只替换 `MiniArch.dll`。测单线程稳态每帧完整工作，含录制、提交或发包和循环计时开销，不含建 World、预热与最终校验。每项 8 对独立进程，AB/BA 轮换，12 块预热、11 块测量，取墙钟中位块，再比较两边进程中位数。复现见 `kb-perf-harnesses.md`，原始 192 行见 [CSV](../docs/reports/2026-12-13-command-stream.csv)（A 旧 B 新，pair 从 0 起；时间列均为 µs/帧，frames 为每块帧数）。
- 早期原版 A/A 两对综合 +0.17%，不能视为单项噪声上界。最终 96 对保留所有样本：`set-three`、`mixed` 各有一次原版异常慢（459.74、106.64 µs）。按每项的**配对速度比中位数**算总分仍为 +27.48%，按两边最短耗时为 +27.29%。小于几个百分点的增益不作为优化承诺。
- 每个场景检查最终存活数、`Checksum`、`CanonicalChecksum`，两个发包场景另比末帧 wire SHA256。`snapshot-only` 保留原先分配型 `Snapshot()`，两边都是 16056 B/帧，其余 11 项测量窗口均 0 B/帧（当前线程）。

| case | 每帧工作 | 原版 µs | 新版 µs | 吞吐增益 | 8 对中更快 |
|---|---|---:|---:|---:|---:|
| `existing-set` | 10k 同原型 Set | 72.334 | 54.102 | +33.7% | 8 |
| `existing-set-multi` | 10k 四原型交错 Set | 104.108 | 78.145 | +33.2% | 8 |
| `existing-add-remove` | 10k 分半轮换 Add/Remove | 277.500 | 246.569 | +12.5% | 8 |
| `create-small4` | 换 500 个四组件实体 | 32.991 | 30.763 | +7.2% | 8 |
| `create-duplicates` | 换 500 个、覆盖写 | 31.458 | 28.901 | +8.8% | 8 |
| `create-destroy` | 换 500 个双组件实体 | 22.097 | 21.728 | +1.7% | 8 |
| `snapshot-only` | 1k Set + Snapshot + Clear | 10.968 | 10.083 | +8.8% | 8 |
| `set-three` | 10k × 3 类型交错 Set | 243.389 | 139.219 | +74.8% | 8 |
| `tiny` | 10 Set + 换 10 个实体 | 0.830 | 0.793 | +4.6% | 8 |
| `mixed` | 4096 Set + 256 结构变更 + 换 512 个实体 | 80.987 | 65.475 | +23.7% | 8 |
| `clone` | 512 次 Clone、覆写、销毁旧实体 | 136.273 | 47.253 | +188.4% | 8 |
| `relay` | deferred + 引用 + SnapshotInto + Clear | 33.970 | 30.820 | +10.2% | 8 |

**为什么变快，哪里没有变快**（以下时间均为 µs/帧，阶段各自取进程中位数，不要求加和等于总耗时）：

- `set-three` 录制 165.42 → 84.78，三类型轮换恰好让旧两槽缓存反复失效。`existing-set` 提交 29.38 → 18.05，来自普通帧判活与写入合并；另测去掉 flat 列基址复用的方案，提交回到约 42，故保留该复用但不保留每条 Set 的 location 数组。
- `clone` 录制 120.08 → 31.87；本场景主要消除每次 Clone 对渐长 Destroy 列表的全扫，**没有**大量已有 Set，不能拿它给 overlay 索引算收益。两种索引都按需建，以跨帧保留容量换时间。
- `existing-add-remove` 新版 Submit 仍占 215.83 / 246.57，瓶颈在结构迁移；`create-destroy` 接近持平。尝试丢弃四槽物化计划、逐次查列的版本拖慢了创建，未保留。`tiny` 的 Submit 本身从 0.337 到 0.348，整帧小幅收益来自录制。

**独立交叉验证，不并入主分**：`CommandBufferGame.Perf -- --scenario MiniStream --warmup 1 --measure 3`，同一 Release 程序只换运行时，固定核交错 4 对。下表为完整游戏模拟 tick 的 ticks/s，含 query。计时制两边帧数不同，不能拿末帧 checksum 做跨版本对拍；没有一项达到 +20%。HeroLight 仍有 harness 分配，见 `kb-commandstream-game-perf.md`。

| 场景 | 原版四轮 | 新版四轮 | 两边中位吞吐比增益 |
|---|---|---|---:|
| SteadyCombat | 5127.4 / 5124.7 / 5044.4 / 4985.3 | 5841.8 / 6014.0 / 5939.5 / 5978.5 | +17.20% |
| ParticleStorm | 3536.1 / 3437.5 / 3550.7 / 3537.3 | 3714.9 / 3760.5 / 3688.9 / 3696.1 | +4.77% |
| HeroLight | 593609.6 / 594326.7 / 593857.4 / 601478.3 | 642565.2 / 641329.3 / 630667.6 / 649374.0 | +8.06% |

**额外边界实验**（一次性 Release runner、单场景独立进程、6 对交错、每进程 15 块预热后取 11 块中位数，结果非门禁）：

- 4096 个实体换代，各写 4 个 int 组件。先创建全部再按列录制，初版切片在容量恰超 16384 时扩容，首帧分配从 1652240 涨到 1915432 B，吞吐回退约 16%。最终只给最新实体连续尾追加，旧实体扩区间时直接预留，按需记录可写上界；首帧 1522192 B，稳态 338.80 → 308.77 µs。按行录制 312.80 → 310.79 µs，基本持平。大量交错或稀疏形状仍可能留下空洞，不能由此推出普遍省内存。
- 8000 个 128 B 组件 Set 的旧版进程耗时在 137–171 µs 间波动，新版 150–159 µs，不能证明有稳定收益。1024 Set 后交替 Destroy 与 Clone 1024 次：1245.39 → 101.78 µs，首帧分配反而从 291808 增至 388776 B（索引成本）。

**正确性**：固定 seed 20240601，real / deferred 各 4000 帧，带快照混合与无快照两条路径，共 16000 帧；逐帧双 checksum、发包摘要、操作数、异常探针等输出与基线字节一致。混合模式提交后副本 Replay 无分歧（real 丢弃帧后重新 Clone 对齐 allocator）。另有差分未覆盖的旧 bug：非法 `Entity(-2, seq)` 可误命中 `Entity(-1, seq)`，已在原版实证并单独修复。8 个新增用例见 `CommandStreamStorageTests`。

## 认知模型

把 CommandStream 看成“append-only intent + 单次消费裁决”，不是 World 的事务镜像：

- record 尽量只分类和追加；
- consume 统一处理依赖 World 当前状态的校验；
- Submit 和 emit 必须共享同一过滤、排序与 placeholder 语义；
- `Clear()` 丢弃 intent，`Submit()` 消费 intent，`Snapshot()` 只编译 intent。

## 入口

- owner/state：`CommandStream.cs`
- record：`CommandStream.Record.cs`
- consume/preflight：`CommandStream.Submit.cs`
- typed store：`CommandStream.ComponentStore.cs`
- pending：`CommandStream.Pending.cs`
- wire：`FrameDelta.cs`（`Deserialize` 是唯一的 wire→delta 入口；`FromWire`/`HasEntity` 现为测试 helper `TestDelta.FromWire` / `FrameDeltaTestExtensions.HasEntity`）、`World.cs` `ReplayCore` 与 `World.EntityLifecycle.cs` `EnsureReplayReservation`
- 测试：`tests/MiniArch.Tests/Core/CommandStreamTests.cs`、`FrameDeltaDeterminismTests.cs`

## 坑点

- 不能把 `Snapshot()` 当作无 World 的纯 emit：它会使用 source World prune stale existing command。
- 不能跨结构变更复用 preflight row、column index、ChunkView 或裸 span。
- strict Add/Set/Remove 契约不能为吞吐放松；Remove 缺失保持幂等 no-op。
- `CommandStream` 不支持并发调用；并行计算必须在调用方完成同步后再录制。
- **`FrameDelta` 热路径的 JIT 陷阱（2026-12-01 实测）**。改编解码器前先用 `DOTNET_JitDisasm` 看汇编，不要只看源码：
  - 把 `ref int pos` 传给不内联的方法会让 `pos` 地址暴露：整个循环都在栈上读写它，Create Replay 因此慢了 4–9%。慢路径要按值收 `pos`，再返回新 `pos`（或打包成 `ulong`）。
  - `AggressiveInlining` 不是保证：调用方的内联预算用完后，后面的 helper 照样变成 call。typed `EmitToDelta<T>` 只留 `AddComponentData` 一个内联点，常量 `SizeOf<T>` 才能把 size varint 折叠掉、把 payload memmove 变成一条 mov。把写入器全标 `NoInlining` 同样会丢掉折叠（Set snapshot 76 → 128 µs）。
  - 解码循环放在 `try` 里会降低寄存器分配质量（`Deserialize` 慢 34%）。循环要移到 `try` 外的 `NoInlining` helper。
  - 反过来，被调方太小也会出事：一个很小的 handler 会把大方法（`ApplyRawAdd` → `MoveEntity`）整个内联进来，预算用完后 `TryGetLocation`、`GetColumnRef`、`CopySmall` 这些小方法反而变成 call（Add/Remove 帧慢 9%）。让大方法单独编译（`NoInlining`），它内部的小方法才会全部内联。
  - 热循环里的“查缓存，未命中就重建”只能内联命中检查：重建路径会把 `World.GetOrCreateArchetype` 等大方法拉进来，预算用完后写列的 `GetColumnRef`/`CopySmall` 变成 call（2026-12-01 物化计划第一版 create2 Submit 慢 12%）。未命中路径放进 `NoInlining` 方法。
  - 循环里的 decoder 不能以 `ref` 传出去，否则整个 decoder 都留在栈上；要传就传拷贝（`var payload = decoder; ...; decoder = payload;`）。
  - 量 Replay 时每个场景单独一个进程：Dynamic PGO 按先跑到的场景决定 `ReplayCore` 的内联和布局。
  - 不要为了好读重排 `ReplayCore`（2026-12-05 实测）：`mapLen` 改读字段、连续 Set 抽成 `NoInlining` 方法、placeholder 解析或插值 throw 移出，四种写法慢 5–13%。反过来，从 decoder 里拿掉每 op 都做的工作（逐 op 计数）能让它快 5%。见“2026-12-05 可读性清理”。
  - 录制 API（`Add/Set/Remove/Destroy/Create`）都是 `AggressiveInlining`，会内联进用户方法。用户方法连写很多 Add 时内联预算会耗尽，此后的 Add 可能“半内联”：外层内联了，里面的 helper 反而成了 call，比整个 Add 是一次 call 更慢。所以录制路径上任何被内联 helper 的 IL 变大（哪怕只是再抽一个 `AggressiveInlining` 子方法）都要跑 Hero 门禁，seglab 测不出来。冷分支（placeholder 查找）放进 `NoInlining` 方法。排查方法：Attack-only、10 s 的 Hero 副本做交错 A/B，`dotnet-trace collect` + `dotnet-trace report <file> topN` 看自时间，再用 `DOTNET_JitDisasm` 对比热方法的 call 列表与 inlinee 数。
- Replay 的 Set 基址（`ReplayCore` 的 `setBase`）只在 `setArch` 有效时可用；任何非 Set op 都必须先清空 `setArch`，因为 `GrowFlat` 会换掉 `_data`。回归测试 `Replay_set_after_archetype_growth_writes_to_current_storage` 去掉这一行后得到 X=128 而不是 2001。测试的写值必须随步骤变化，否则陈旧写入的值和正确值一样，测试发现不了。
- seglab 的 decode-only 循环必须用 `SkipCreatePayload` 跳过 Create 载荷；否则错位后会读到非法 op 字节（这是工具的 bug，不是库的 bug）。
- 自己生成的 local delta 只有在显式 `Replay(delta, resolveSlots: true)` 时解析本 stream 跟踪的 `EntitySlot`；网络反序列化副本没有本地 slot ownership。
- `FrameDelta.Validate()` 是不可信 wire 的结构预检，不提供 target World rollback。
- **不要把 real-id delta Replay 回产生它的 World**：producer 仍持有这些 reservation，`EnsureReplayReservation` 会在任何 mutation 前拒绝（2026-11-30 合同反转；旧的"复用 producer reservation"豁免已删）。producer 用 `Submit`（authority 先 `SnapshotInto`/`Snapshot` 再 `Submit`）应用自己的帧；placeholder 流的自我 Replay 不受影响。
- `Clear()` 经 `ResetFrame()` 清空帧（stores、pending/destroy 计数、pending 范围、batch buffer 长度、`_lastCreated*`、`_frameTimeline`、`_pendingReplay`、Clone 索引）；新增帧级字段时只改这一处。`_trackedBySeq` 与 `_submitEpoch` 刻意不在其中。
- `_submitEpoch` 只能在“所有活 pending slot 都已知仍在预留”时同步到 `World.ReservedReleaseEpoch`：帧重置后、`PreValidatePendingSlots` 扫描后、以及释放前已同步的取消之后。在别处同步（2026-12-01 前 `CreateImpl` 和每次取消都会同步）会把外来释放（另一个 stream Replay 未校验的裸 Release）藏起来，`Submit` 就跳过 slot 检查、物化出幽灵行（`BUG_Pending_slot_released_by_unvalidated_replay_stays_rejected_after_more_recording`）。
- 不要加 World 级的 per-stream 状态检查（2026-12-01 删掉的 DEBUG `_deferredEpoch` 就是反例）：一个 World 可以挂多个 stream，任何 stream 的 `Clear` 都会改 World 级计数，Debug 与 Release 的行为因此分叉（`BUG_Placeholder_lookup_survives_another_deferred_streams_clear`）。
- 写出/录制热路径里，数组元素结构体不要带引用字段：每次写入都要走 GC write barrier，排序时的搬移也一样。2026-12-01 前 `EmitCreate` 的 `RawComponentValue` 带一个永远等于 `_batchBuf` 的 `byte[]`，去掉它（改成 `ComponentSlice(Type, Offset, Size)`，数据缓冲单独传给 `AddCreate`）后 create6 编码 253 → 141 µs。
- CommandStream 的追加缓冲（stores、batch 切片和值、`_pendingBatch`、destroy 列表、tracked slots、resolve map、preflight 数组、ComponentStore 条目与 `_next`）都经 `ArrayGrowth.EnsureLength`/`NextLength` 增长（2026-11-30 取代 `CommandStream.EnsureCapacity<T>` 与魔数上限；调用方传的是长度 `index + 1`，不是索引）。`FrameDelta` 的增长是另一套（`Reallocate`，见下一条），不归它管。
- `SnapshotInto` 会按 `GetSnapshotCapacityHint()`（store 条目 + pending create + destroy 的估算）预分配复用的 target；`FrameDelta.EnsureCapacity` 与写入期 `EnsureOperationCapacity`（`BeginOperation` 的慢路径；2026-12-05 起合并了原 `Grow`，预算检查不再做两遍）共用一个至少翻倍的 `Reallocate`，所以每帧略增长的复用 target 只重分配 O(log n) 次（`BUG_reused_SnapshotInto_target_grows_geometrically`）。不要再加"按 hint 精确 resize"的路径。
- `CaptureState()` 只拒绝尚有 real-id reservation 的 World，不要求每个 stream 为空。成功 `RestoreState()` 推进 World 命令时间线；旧活跃帧在消费、继续预留/Clone 或取消 pending entity 时抛 `InvalidOperationException`。existing-entity Add/Set/Remove 仍可 append，但旧帧无法消费。`Clear()` 安全丢弃旧 buffers 后，同一 stream 可重用；不要把跨 Restore 的 `Entity`/ref/span/`EntitySlot.Value` 视为仍有效。详见 `docs/api.md` Rollback contract 与 `kb-snapshot-persistence.md`。
