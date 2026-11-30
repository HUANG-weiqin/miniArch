---
title: Command Stream Runtime
module: MiniArch.Core CommandStream
description: CommandStream 的 typed-store 录制、consume-time 校验、Submit/Snapshot/Replay 确定性、async ownership 与回滚时间线契约
updated: 2026-11-30
---
# Command Stream Runtime

## 这个模块是干什么的

- `CommandStream` 是单线程、sealed、可内联的延迟录制器，也是 Submit、Snapshot、Replay、pending materialize、component store 与 async lifecycle 的唯一 owner。
- record 与 consume 都由调用线程独占；并行计算应在调用方汇总后交给一个 `CommandStream`。
- `FrameDelta` 是可序列化操作序列；端到端帧同步见 `kb-lockstep-playbook.md`。
- **2026-11-30 收敛（结论）**：只有一种创建实体的方式（`Create()` + `Add<T>()`，`CreateMany` 已删除）；entity-id 模式在构造时固定（`new CommandStream(world, deferredEntities: true)`），一帧不能混用 placeholder 与 real-id create；real-id delta 不能 Replay 回产生它的 World（producer 用 `Submit` 应用自己的帧）；`Snapshot()` = `new FrameDelta()` + `SnapshotInto`，两个 async 入口共用一个核心。

## 架构

核心文件：

| 文件 | 职责 |
|---|---|
| `CommandStream.cs` | 字段（含构造时固定的 `_deferredEntities`）、record helper、clone、clear、`ResetFrame`、deferred/frozen state |
| `CommandStream.Record.cs` | public mutator；existing component command 的无锁 append |
| `CommandStream.Pending.cs` | pending batch materialize（含 homogeneous run）、placeholder resolve、`VisitPendingEntities<TSink>`（预算与 writer 共用的 pending 遍历） |
| `CommandStream.ComponentStore.cs` | typed entries、stale prune、preflight、apply/emit |
| `EntityFieldResolver.cs` | Entity-bearing component graph validation、actual CLR offsets、InlineArray stride、in-place resolution |
| `CommandStream.Submit.cs` | Submit/Snapshot/Replay、async handoff、consume preparation |

这些文件组成唯一的 `public sealed partial class CommandStream`。`FrozenState` 仍是必要的内部 async ownership 边界：active recording state 与后台只读 build state 不能合并。

### 数据流

```text
Create/Clone ──→ pending batch ──→ materialize or emit Create
Add/Set/Remove(existing) ──→ ComponentStore<T> ──→ prepare/prune → (flag 驱动 Entity 引用守卫) → apply/emit
Destroy ──→ destroy list ──→ entity-shape wire 守卫 → final phase
```

Submit 的 typed apply (`ApplyPrepared`) 与 Snapshot/async 的 wire emit (`EmitPrepared`) 消费相同的已准备帧，阶段顺序统一为：Create → Component Ops → Destroy。改变阶段或集合顺序前，必须证明 Submit 与 Snapshot→Replay 仍收敛且 free-list 演化一致。

## 决策

### record 与 consume 只有一个 owner

`CommandStream` 直接拥有 `Create/Track/Add/Set/Remove/Destroy/Clone` 与全部 consume API。删除并行录制后，原本只为两个策略共享实现而存在的 public base 没有独立身份或生命周期，因此与并行 recorder 一并删除，不保留兼容 shim。

### pending entity 折叠为最终创建状态

同批次 `Create/Clone` 返回的 pending entity，其 `Add/Set/Remove` 写入 batch side table，materialize 时只构造最终组件签名和值：

- 中间 Add→Remove、重复 Set 不产生独立 Watch transition/value event；placeholder resolve 与 emit/materialize 一样只读取 last-wins 后的有效值，superseded batch bytes 不参与语义。
- `Destroy(pending)` 取消创建，并按确定性顺序释放 reservation；取消后的句柄不能再作为命令目标。对这种非法序列，不承诺所有录制/消费入口统一容错，校验边界拒绝属于预期。其他有效组件值若仍引用该 placeholder，会在 allocator/target/worker 变化前 fail-fast。
- **（2026-11-30 删除）`CreateMany`**：曾是 8 个泛型重载 + `ICreateManyWriter<...>` 的批量初始化 API，带一套 `CreateManyGroup` 机制（group 一致性/重复 writer 类型的特殊拒绝、bulk `AllocateRows(n)`）。它是 pending batch 的第二种表示，bulk 分配还让 chunk 布局随创建路径变化；仓库外无使用者。现在批量创建就是连续 `Create()` + `Add<T>()`，consume 期的 homogeneous run（见下文 2026-09-01 段）复用 schema/archetype/列查找。组件 ID ≥512 是合法输入，由 `HighComponentIdCommandStreamTests.Pending_create_accepts_component_id_above_511` 覆盖。

### existing component command 在 consume 时判定存活

`Add/Set/Remove` 录制 existing handle 时不读取 World。所有消费入口先执行：

```text
PrepareStores()
  → ComponentStore<T>.PrepareForConsume(world, buildSetLocationCache)
```

prune 按完整 `Entity(Id, Version)` 丢弃“record 时已 stale”和“record 后才 stale”两类命令，防止复用 Id 被误写。Snapshot、SnapshotInto 和两个 async 入口也走同一流程，所以安全裁决不只存在于 Submit。

pending/foreign placeholder 的 `IsPlaceholder` 仍在 record 阶段用于本地分流；它不是 World liveness 检查。

回归入口：

- `BUG_stale_existing_entity_set_is_skipped_so_submit_matches_replay`
- `BUG_existing_entity_that_becomes_stale_before_consume_is_skipped_so_submit_matches_replay`
- `SubmitAndSnapshotAsync_skips_existing_entity_commands_that_become_stale_before_consume`

### 零校验契约与 `Validate()`（2026-08-06）

**默认语义：CommandStream 的 Submit/Snapshot/async 路径不做语义校验**（组件存在性等）。语义校验由 `public void Validate()` 显式提供；它幂等、声明无副作用，并在首个违规处抛 `InvalidOperationException`（错误消息含实体 id + 组件类型）。

- **`Validate()` 保证**：占位符生命周期（batch last-wins dedup + store lazy-offsets、deferred-aware）、组件 store strict presence（Add 必须缺失 / Set 必须存在 / Remove 缺失 no-op）；只准备 stream 内部 scratch，不消费命令、不改 World/free-list。cancelled-batch free-list alignment 只在真正 consume 时执行。
- **`Validate()` 不覆盖**：slot reservation（每个 consume 入口首步、只跑一次的 `PreValidatePendingSlots()`；其后的 `AlignCancelledBatchFreeListOrder` 只重推 free entry、`ResolveDeferredCreates` 只预留 fresh id，都不能释放 pending slot，所以 2026-11-30 删掉了第二次调用）、FrameDelta 预算（Submit/Snapshot 期 `PreflightFrameDeltaBudget`）。
- **不调 Validate 的后果**：组件存在性违规在 apply 期抛（消息统一 `"Entity {X} does not have component {T}."`），**部分应用**（前序 batch/store 已落地，reserved ids 由内部清理释放）；`SubmitAndSnapshotIntoAsync` 失败时 **target 内容未定义**（旧 "target remains unchanged" 承诺撤销，见 async 节）。

#### 库能力守卫（P0 裁决，不可移入 Validate）

未知/已取消占位符引用（`Entity(-1, seq)`）、非法显式 entity shape 与真正不可解析布局（例如 Entity-bearing `LayoutKind.Auto`）**绝不落库/落 wire**——这是 lockstep 分叉防线（源端静默应用/发出 → 副本 Replay/`FrameDelta.Validate()` 拒绝），不是组件存在性等语义校验。Nested Entity 本身合法，必须由 source 与 Replay 使用同一完整 offsets 合同发现并解析：

- **record 期泛型静态探测**：`FieldKinds<T>`（`static readonly bool HasEntityFields` + `static readonly int[] Offsets` + 静态 ctor，ctor 永不抛——布局失败保守置 `HasEntityFields=true`，由扫描器抛）；无 Entity 字段类型每值 1 次 static 读 + 1 分支。探测点 = `WritePendingComponent<T>`（batch 写前）+ `CommandStream.Add/Set<T>` 的 store 分支。
- **Clone raw 导入探测（非泛型）**：Clone 从 World/raw archetype 复制字节时无泛型类型可用，走 `FlagFrameIfMayContainPlaceholder(ComponentType, ReadOnlySpan<byte>)`：`GetOffsets` 返回完整 nested/InlineArray offsets，仅在实际 Entity 字段为 placeholder 时置 flag（值探测）；真正布局失败（例如 Entity-bearing `LayoutKind.Auto`）保守置 flag但 Clone 期不抛（布局错误由 consume 扫描器在原有时机抛）；flag 已为 1 直接返回。探测点是 `CloneMaterializedComponents` merger 的**最终有效 values**，而不是可能被 store overlay 覆盖/移除的旧 World 值。`CopyComponentsFromBatch`（pending source clone）的字节源均由已探测的提交路径产生，无需重复探测。
- **显式 endpoint 探测**：Destroy 的非法 shape 置同一 flag；普通 `Entity` 组件引用仍走现有 resolver。合法 real 只做可内联 `Entity.IsValid` 分支，flag 已置位后不重复写入。
- **帧级 flag**：`FrozenState.MayNeedEntityReferencePreflight` 是单线程录制状态中的单调 `bool`，由 record 路径置位、`Clear`/`SwapOutState` 复位；async worker 不读取该字段。
- **consume 扫描器**：Submit/Snapshot/SnapshotInto/PrepareAsyncHandoff 在 reserve/free-list/materialize/emit **前**调 `PreflightEntityReferences()`——首行读 flag，`false` 直接 return；`true` 时扫描有效的显式目标与 component refs/layout。batch 扫描（`RejectBatchEmbeddedPlaceholders`）2026-11-30 改为与 `ResolveDeferredCreates` 同形：每个 batch `DeduplicateBatchChain`（last-wins，`MaskBuilder.TrySet` 做 <512 的位集，≥512 走 `HasNewerEffectiveComponentType` 线性 fallback）→ `GetOffsets` → `RejectEmbeddedPlaceholders`，索引 buffer ≤64 时 stackalloc、否则 ArrayPool；删除了 per-stream 的 `_scanFieldKind` 字节判定缓存（重复了 `EntityFieldResolver` 的全局缓存）。store 侧 lazy-offsets；deferred-aware：同帧合法 placeholder 放行。`GetOffsets` 返回完整 nested/InlineArray offsets；只有 Entity-bearing Auto 或真正无法解析的布局失败。**原子拒绝**：失败不消耗 id/version（v1 保留）、不会发出本地 `FrameDelta.Validate()` 拒绝的 wire。
- `Validate()` 绕过 flag 全量扫（`useFlagFastPath: false`，用户显式调用）。

#### 5.2 nested Entity offsets 合同

- cold scan 递归验证 Entity-bearing layout，再用实际 CLR managed field offsets 收集绝对偏移；InlineArray 使用 `ComponentSizeCache.GetSize(elementType)` 作为 stride，不使用 marshaling size。
- 每条递归路径使用 recursion stack（进入 Add、finally Remove），结果排序、去重并验证 Entity range 位于 root component size 内；exact explicit alias 可去重，partial overlap 拒绝。
- `CommandStream`、Snapshot、`FrameDelta.Validate()`、Replay 与 Clone 共享同一缓存 offsets。Nested Entity 不是天然非法；source 与 Replay 必须发现并解析同一完整 offsets 集合，否则会产生 lockstep 分叉。

**历史**：preflight 序列（0fca3eb，2026-07-25 引入 Submit 隐式 4 项 preflight）→ 08-05 flag 优化（`MayContainPlaceholder` record 探测 + 帧级 flag）→ **08-06 语义校验抽为 `Validate()` + 守卫保留**（探测改 `FieldKinds<T>` 泛型静态，修复 P0#1/P0#2）。期间两版统一扫描器性能实验（-7.6% / -5.4%）后定稿为 flag 驱动方案（-3~-6% 噪声带，门控 A/B 见 `kb-hero-pipeline-regression.md`）；当时扫描器自带的字节判定缓存已于 2026-11-30 删除（见上条）。

Set-only 且全 store 无结构命令时，`PrepareForConsume` 在 prune stale entity 的同时构建 Set location cache，Apply 复用 row/archetype，避免第二次读取 `EntityRecord`。cache 是单一状态机：`None`、`UniformArchetype`、`PerEntryArchetype`。任一 component store 含 Add/Remove 时全局禁用 row cache（`BUG_set_preflight_row_cache_is_disabled_when_any_store_is_structural`）。

这些守卫防止已知用户契约错误导致 lockstep 分叉或部分提交，但不是通用事务系统。灾难性异常或未建模的内部失败仍不承诺 rollback；Replay 也没有通用事务语义。

### async frozen-state ownership

`SubmitAndSnapshotAsync` / `SubmitAndSnapshotIntoAsync` 在 active state 仍由调用线程独占时完成：flag 驱动 Entity 引用/布局守卫（`PreflightEntityReferences()`，仅 flagged 帧全量扫）与 FrameDelta 整帧预算 preflight；real-id 输出中尚未 resolve 的 pending Reserve/Create 端点按合法 Entity 最大 wire width（5B id + 5B version）计费。守卫失败时不消耗 id、不 handoff、不启动 worker。之后才允许 free-list 对齐、placeholder real-id resolve、state swap、worker 启动和本地 materialize。worker 创建后登记 `_pendingFrozen/_pendingTask` ownership；若内部 Submit 随后失败，先观察 worker 完成再回收 frozen state，并保留原同步异常。API 返回 task 前本地 apply 已同步完成；worker 可以跨 World.RestoreState 编码旧帧的历史 delta，且单一 `_pendingTask` 字段不表示所有在途 worker 已结束。

async real-id 输出会省略仍是 placeholder 的 cancelled deferred batch：这类 Create 从未触碰 source allocator，因此不能为它发 Reserve+Release；immediate real-id cancellation 仍必须发 Reserve+Release，镜像 record 期已经发生的 reserve/release。

因此“不被本地 Submit、Entity 引用/布局守卫或 FrameDelta 预算接受的 frame”不会先交给后台 worker。**target 语义（`SubmitAndSnapshotIntoAsync`）**：mandatory 守卫失败发生在 `target.Clear()` 前 → target 未动；其他 consume 期错误（如存在性违规）可能已 Clear 或部分写入 → **失败时 target 内容未定义**（旧 “target remains unchanged” 承诺已撤销，由 `Contract_*` 测试锁定）。

### deferred entity 两种模式（构造时固定）

| 构造 | `Create()` 返回 | Snapshot 产物 | 用途 |
|---|---|---|---|
| `new CommandStream(world)`（`deferredEntities: false`） | World 预留的 real Entity | real-id delta | 单 host / authoritative server |
| `new CommandStream(world, deferredEntities: true)` | `Entity(-1, seq)` placeholder | placeholder delta | 独立 World 的多 host lockstep |

- **模式在 stream 生命周期内不变**（2026-11-30，`readonly _deferredEntities`；公开的可写 `DeferredEntities` 属性已删除）。旧的可变属性允许一帧内混用两种 create，real-id wire 假设 batch 顺序等于 source 分配顺序，混用帧会产出副本无法 Replay 的 delta（已核实的 C4 witness）；为此存在的 `ThrowIfSnapshotHasImmediateEntities` 与 real-id 模式下 deferred 解析的特例一并删除。`DeferredCreateTests.Entity_id_mode_is_fixed_at_construction` 记录该合同。
- placeholder 只在当前 stream/batch 内有效。跨帧持有解析结果使用 `EntitySlot` + `Track()`；不要手写 placeholder→real map。

### FrameDelta 结构与预算边界

非层级 opcode 的数值/格式保持；旧 `0x04`/`0x05`（AddChild/RemoveChild）必须在可避免的 World 修改前明确拒绝，不能忽略或重编号。旧关系数据迁移见 `kb-hierarchy-runtime.md`。

生产端与消费端共享硬上限：`MaxOpsPerFrame = 1_000_000`、`MaxFrameBytes = 16 MiB`（固定值；超限消息不再建议"调大上限"：producer 侧提示拆帧或减少 payload，receiver 侧只陈述违规，`Deserialize` 的 `ArgumentException.ParamName` 为 `wire`）。操作数属性是 `FrameDelta.OperationCount`（原 `DeltaCount`）。每个 `FrameDelta.Add*` 在写任何字节前精确检查完整 operation，避免超限时留下半条 op；`Snapshot` / `SnapshotInto` / 两条 async submit+snapshot 路径在 deferred id resolution、改写 target、swap frozen state 或提交 World 前先跑 flag 驱动 Entity 引用/布局守卫与整帧预算 preflight。real-id 模式无法在不修改 allocator 的前提下知道 placeholder 将得到多宽的 id/version，因此 尚未解析的 pending Reserve/Create 端点预先按最大 10B Entity wire 计费；组件 payload 仍按其固定字节尺寸计费。因此 producer 不会返回随后被副本 Replay 拒绝的 dangling-placeholder delta，预算失败也不会消费 allocator id/version。

预算 pass 与 writer 共用同一个 pending 遍历 `VisitPendingEntities<TSink>`（struct sink：`BudgetSink` 包 `FrameDelta.Budget`，只在 real-id 模式为未解析 placeholder 按最大宽度计费；`WriterSink` 写 wire），字节不变；store 级 `AccumulateDeltaBudget`/`EmitToDelta` 与 Destroy 循环仍是两侧各一份直接循环（每条目一次调用，漂移风险低，统一需在 ComponentStore 里加虚转发，未做）。常规帧先用 O(store 数) 的保守 upper bound 证明安全，只有接近上限时才扫描，因此 `snapshot-only` A/B（10k Set，Release，1s warmup + 3s measure，各 3 次中位数）保持 42909.3 → 43014.0 ticks/s（+0.2%，噪声内）。已解析 endpoint 的扫描与实际 writer 共用 sizing 规则，由 `Budget_matches_writer_for_every_operation_shape` 守卫；未解析 real-id placeholder 则由 `Real_id_budget_uses_max_wire_width_for_unresolved_placeholder_endpoints` 锁定保守上界。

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

consume prune 必须同时刷新 stream 的 store-dirty 汇总。若 stale-only entries 全被删除，`Submit()` 返回 `false`、Snapshot 为空，async 路径不应因旧 `_hasStoreCommands` 启动无效工作；单线程 delayed-stale、async 与 consume 前 ID reuse 回归共同守卫该契约。

### 2026-08-31 当前热点复核

设施修复前 Release 专项 runner 的三进程中位数：`existing-set` 约 13.9k ticks/s（record 58%、submit 42%），`existing-set-multi` 约 9.5k（record 41%、submit 59%），`existing-add-remove` 约 2.46k（record 10%、submit 90%），稳态 `create-destroy` 约 23.2k（record 27%、submit 73%）。纯 Set 的叶子采样只剩 direct apply 与 prune/cache build，继续改 record/JIT 形状的风险高；结构迁移的大头属于 `World`/`Archetype` owner，不应包装成 CommandStream 微优化。

真实 `HeroComing.Perf` Movement 的 8 秒 CPU sampling 中，`CommandStream.Submit` inclusive 约 49.4%；其中 pending materialize 是最明确的 CommandStream 内部热点（`MaterializePendingBatches` inclusive 20.4%、`MaterializeFromBatchBuffer` 16.8%、`DeduplicateBatchChain` 2.5%），而 component store 下的 `ApplyTypedAdd` / `MoveEntityCore`（2026-11-30 起合并为 `MoveEntity`）/ shared-column copy 是 World 存储迁移成本。当前优先证据方向因此是：

1. 普通 homogeneous pending Create 是否能在 consume 期复用同一 schema/archetype/column metadata；先与当时的 `CreateMany` bulk path（2026-11-30 已删除）按真实小批量和 1k/10k 批量对照，未达到端到端门槛不新增自动分组状态。
2. create-heavy Snapshot/async emit：当前 budget 与 emit 都逐实体 collect/sort，且逐实体租还 `RawComponentValue[]`；先补 workload，再判断是否只需 pass-local scratch 与 capacity hint。
3. `Stores` 全表扫描只在 8/64/256 注册类型斜率成立时再引入 active-store 机制；无 store 帧可优先评估现有 `_hasStoreCommands` 的边界短路。

同日审计发现旧 `CommandStream.Profile` 不能裁决小于约 5% 的差异：吞吐分母使用名义 `measureSec`，阶段计数的“ns”实际是 µs，测量循环周期调用 `GC.GetTotalMemory(false)`，`Checksum` 未被消费，单场景过滤仍会构造前序场景，trace ready 在 attach delay/warmup 之前；`create-small4` / `create-duplicates` 还会让 World 无界增长（短测曾达约 1490 万 / 1680 万 live entities、+769MB / +1465MB heap）。设施现已改用实际 elapsed 与正确的 ns→µs 输出，在热循环外测 heap 并消费结果 oracle，先按名字过滤，两个 create 场景改为 2000 live 的环形稳态；profile start/stop marker 也把 trace 限定在目标场景 warmup 后的 measurement 内。旧口径的所有 ticks/s 与新结果不得直接横比；未改变 workload 的场景，其旧 phase 百分比只依赖同一错误单位下的 phase sums，仍可作为方向性证据，两个 create 场景则连百分比也不可横比。

CPU 频率与后台进程会让独立进程结果明显波动。候选 A/B 应使用同一 affinity、预构建二进制和 AB/BA 交错配对，至少 7 对；按每对 `candidate/baseline` 比值取中位，并要求至少 5/7 同方向。Defender 或其他后台负载污染的 pair 丢弃，单次更快不算证据。

### 2026-09-01 homogeneous pending Create run

普通 pending Create 现在只在 consume 期识别连续至少两个相同 simple schema 的 run，并复用一次 types、mask、archetype 与 column lookup。simple schema 要求 raw count 为 1..512、链长精确、无 Remove/duplicate/high-id，且有序 type 序列一致；cancel 是边界（当时的 CreateMany group 也是，已随 API 删除）。不满足时仍走原 per-entity dedup/materialize。`Homogeneous_pending_run_skips_cancelled_entity_in_the_middle` 覆盖中间取消。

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
- 自己生成的 local delta 只有在显式 `Replay(delta, resolveSlots: true)` 时解析本 stream 跟踪的 `EntitySlot`；网络反序列化副本没有本地 slot ownership。
- `FrameDelta.Validate()` 是不可信 wire 的结构预检，不提供 target World rollback。
- **不要把 real-id delta Replay 回产生它的 World**：producer 仍持有这些 reservation，`EnsureReplayReservation` 会在任何 mutation 前拒绝（2026-11-30 合同反转；旧的"复用 producer reservation"豁免已删）。producer 用 `Submit`（或 `SubmitAndSnapshotAsync`）应用自己的帧；placeholder 流的自我 Replay 不受影响。
- `Clear()` 与 async 的 `SwapOutState` 共用一个 `ResetFrame()`（stores、FrozenState 计数、pending 范围、batch buffer 长度、`_lastCreated*`、`_hasStoreCommands`、`_frameTimeline`、`_deferredSeq`、`_pendingReplay`、DEBUG epoch）；新增帧级字段时只改这一处。`_trackedBySeq` 与 `_submitEpoch` 刻意不在其中。
- CommandStream 的追加缓冲（stores、batch heads/comp counts/buffer/comps、`PendingBatch`、destroy 列表、tracked slots、deferred 数组、resolve map、preflight 数组、ComponentStore 条目与 Set-location 缓存）都经 `ArrayGrowth.EnsureLength`/`NextLength` 增长（2026-11-30 取代 `CommandStream.EnsureCapacity<T>` 与魔数上限；调用方传的是长度 `index + 1`，不是索引）。`FrameDelta` 的增长是另一套（`Reallocate`，见下一条），不归它管。
- `SnapshotInto` 会按 `GetSnapshotCapacityHint()` 预分配复用的 target；`FrameDelta.EnsureCapacity` 与写入期 `Grow` 共用一个至少翻倍的 `Reallocate`，所以每帧略增长的复用 target 只重分配 O(log n) 次（`BUG_reused_SnapshotInto_target_grows_geometrically`）。不要再加"按 hint 精确 resize"的路径。
- `CaptureState()` 只拒绝尚有 real-id reservation 的 World，不要求每个 stream 为空。成功 `RestoreState()` 推进 World 命令时间线；旧活跃帧在消费、继续预留/Clone 或取消 pending entity 时抛 `InvalidOperationException`。existing-entity Add/Set/Remove 仍可 append，但旧帧无法消费。`Clear()` 安全丢弃旧 buffers 后，同一 stream 可重用；不要把跨 Restore 的 `Entity`/ref/span/`EntitySlot.Value` 视为仍有效。详见 `docs/api.md` Rollback contract 与 `kb-snapshot-persistence.md`。
