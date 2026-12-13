---
title: 设计决策总纲 — 为什么是这样而不是那样
module: Meta
description: 集中解释 miniArch 每个子系统的设计选择、被拒绝的替代方案及其原因，以及常见"优化提案"为什么是误判。新人必读，读完这个再碰代码。
updated: 2026-12-13
---
# 设计决策总纲

> **读这个之前，你不需要先读其他 kb 页。**
> 这个文档的目的：让一个理解 ECS 基本概念的新人，在 10 分钟内理解 "为什么 miniArch 长这样"，并且不会再提出已被评估过并被拒绝的优化方案。

## 这个模块是干什么的

- 集中记载每个子系统的设计决策和推理链。
- 列出被考虑过的替代方案，以及为什么没选它们。
- 列出"听起来不错但实际上行不通"的优化提案，并解释为什么行不通。
- 这个模块不负责：详细实现、API 契约、性能数据——那些在各自的 `kb-*.md` 页里。

## 架构

- 核心组成：
  - §1 三条基础约束：实体操作 O(1) 直接数组下标、热路径零 GC、多 host 锁步确定性。
  - §2 子系统决策：每个子系统选了什么、拒绝了什么、追溯到哪条约束；§2.12 是 2026-11-30 概念唯一收敛（wave 1-3）的取舍表。
  - §3 常见误判优化：评估过并被拒绝的提案。
  - §4 真正的待办项。
- 推理流向：§1 约束 → §2 决策 → §3 用约束反驳误判提案；§4 只收仍成立、尚未做的事。

## 决策

- 决策正文就是 §2（子系统决策）与 §3（被拒绝的优化提案）。本页自身的取舍只有一条：只写推理链和被拒方案，实现细节、API 契约与性能数据留在各模块页，避免两处漂移。

---

## 1. 三条基础约束

miniArch 的全部设计都从这三条硬约束推导出来。

### 1.1 实体操作必须是 O(1) 直接数组下标

```csharp
EntityRecord record = _records[entity.Id];  // 直接索引，不走稀疏映射
```

这意味着 Entity.Id 必须是 `_records` 数组的密集下标。稀疏映射（Dictionary、二分查找）在热路径上会付出 10-30x 延迟代价。第三条约束（lockstep 多 host）会与这条约束产生张力——这是整个库最核心的设计张力。

### 1.2 热路径零 GC

- 所有进入 archetype storage 的组件类型必须满足 `unmanaged`；运行时辅助对象可以持有数组/引用，但热循环不得产生每帧临时分配。
- 所有数组一次性分配，按 doubling 策略扩容。
- 查询结果通过 Span 零拷贝返回，不创建 `List<T>` 包装。

### 1.3 多 host 锁步确定性

lockstep 要求：N 个独立 host 的 World 在 replay 同一个 delta 序列后达到相同状态，且 entity slot 分配序列一致（`EnsureReplayReservation` 不变量）。

这意味着：
- Entity ID 分配必须是单线程确定的（free-list pop 顺序必须跨 host 一致）
- 确定性比较不能依赖 padding 或 bool 的原始字节：Checksum/CanonicalChecksum/Save，以及 2026-11-30 起的 `WorldDiff`/`WorldDigest`，都经同一字段 plan 比较值（忽略 padding，任意非零 bool 视为 true）；raw-bytes 路径（FrameDelta、Clone）原样搬运整个 cell，存储由 `GC.AllocateArray` 零初始化
- 任何依赖 host-local 状态的逻辑都不能进入确定性路径

**第 1.1 条和第 1.3 条的直接冲突**：第 1.1 条要求 ID 密集（作为数组下标），第 1.3 条要求 ID 跨 host 不碰撞。deferred entity（placeholder）机制就是调和这两条的产物——见 §2.3。

---

## 2. 子系统决策

### 2.1 Archetype + SoA 存储

**选择**：按组件集合（Signature）将实体分组到 Archetype，每个 Archetype 按列连续存储组件数据（Structure of Arrays）。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| Sparse set（per-component dense+p sparse 双数组） | 多组件 query 跨多个数组做交集——对 N 个组件，N 次数据依赖的跳转，cache miss 次数是 archetype 的 N 倍 |
| Per-entity AoS（struct 按行存） | 遍历 Position 时要跳过 Velocity、Health 等无关字段——浪费 2/3 的 cache line |
| 全局组件表（`T[entityId]` 直接索引） | 稀疏 100%——10 万个 slot 只有 1000 个实体有 Position，cache miss 灾难 |

**取舍**：archetype 的代价是结构变更时要跨 archetype 迁移实体（全量组件拷贝）。但这个代价发生频率远低于 query 频率——典型游戏帧：10 次结构变更 vs 500 次 query 迭代。热路径优先。

### 2.2 Entity = `(int Id, int Version)` 而非 packed ulong

**选择**：`Entity` 是两个独立 int 字段。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| 打包成 `ulong`（hi32=version, lo32=id） | Wire 上 placeholder `Entity(-1, seq)` 的 version 是 seq 而非真实 version——必须独立编码。运行时 `IsAlive`、`TryGetLocation` 需频繁单独读 Version——每次 `>> 32` 提取。分离编码本来就是 wire format 的正确形态 |

**结论**：两个 int 是自然形态。打包省的是 0 字节（因为 struct layout 里两个 int 已经紧凑），付出的却是到处提取移位的痛。

### 2.3 deferred entities（placeholder → real ID）

**选择**：`new CommandStream(world, deferredEntities: true)` 的 stream 上 `Create()` 返回 `Entity(-1, seq)`，不碰 World ID 分配器。Snapshot 生成 placeholder delta，Replay 时分配 local real ID。模式在构造时固定（2026-11-30 起；原为可写属性 `DeferredEntities`），一帧内不可能混用两种 create，见 §2.12。

**为什么需要它**：这是 §1.1（ID 必须密集）和 §1.3（跨 host ID 不能碰撞）的直接冲突的解决方案。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| Host ID 分片（高位=hostId, 低位=localId） | host A 创建实体 `(host=0, local=42)` → host B replay delta → B 的 World 也有此实体 → B 的游戏逻辑 destroy 它 → 进 B 的 free-list → B 后续 Create 从 free-list pop 出 `(host=0, 42, version+1)` → "host ID 标识谁创建了实体" 的语义彻底崩了。per-host 分 free-list 则跨 host 实体不能共存于同一个 World，破坏 lockstep 的同构性 |
| 全局哈希查表（Dictionary 替代数组下标） | 放弃 §1.1——每次 entity lookup 变成 ~10-15ns 哈希查找 vs 当前 0.3ns。在 16.7ms 帧预算中占 ~6%，且污染 cache |
| 虚拟内存预留（VirtualAlloc sparse array） | 跨平台不可行（WASM、console），P/Invoke 复杂度与收益不匹配 |

**结论**：deferred entities 是调和两条硬约束的唯一可行解。placeholder/real 两套模式的每一个分支都有来自这三条约束的硬理由。

### 2.4 扁平实体：库不管理父子关系

**选择**：实体是扁平的。`Destroy(Entity)` 只销毁指定实体，`Clone(Entity)` 只复制它自己的组件。实体之间的关系由应用用普通 `Entity` 字段表达，生命周期也由应用决定。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| 内置层级 side-table（2026-10-10 前的 `HierarchyTable`，`393ca72` 移除） | 库要替应用决定所有权、级联销毁、子树克隆和序列化语义；这些规则因游戏而异，却要在 CommandStream、Snapshot、Replay 和诊断里各维护一份 |
| 内置 `Parent` 组件 | 同样把所有权语义放回库里，只是换了存储形状；query 也只按组件类型过滤，不能按值找到某个父节点的孩子 |

**取舍**：应用要自己维护反向索引和清理规则；库换回的是更少的隐式效果和更小的 wire/存档合同。迁移边界与旧存档的拒绝规则见 `kb-hierarchy-runtime.md`。

### 2.5 World 直写 + CommandStream 双路径

**选择**：单线程走 `world.Set(e, pos)` 直写（`archetype.WriteComponentRaw` → `Unsafe.CopyBlock`，单条指令到已知 offset），序列化/网络走 CommandStream 录制 → Submit/Replay。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| 统一 buffer（所有写入都进 per-component 缓冲，EndFrame Apply） | 直写的精髓是一步到位——记录、遍历、Apply 三条路径合成一条。加 buffer 至少 2x 工作量。且直写是立即可见的——调完就能读回来。如果走 buffer，调用方必须知道 "还没 Apply"——引入隐式帧边界 |

**结论**：双路径不是妥协，是服务于不同调用方。单线程追求延迟（直写），锁步延求可序列化（CommandStream）。合并会让两个场景都变慢。

### 2.6 FrameDelta.Concat → 已删除（2026-07-04）

**历史**：`Concat(a, b)` 曾存在为"合并多个 delta"提供方便，但只是纯字节 `Array.Copy` 拼接——不折叠、不压缩、不语义合并。两次 `Replay(a); Replay(b);` 完全等价，零信息增益。生产代码零调用方，仅测试和示例在自我证明。已删除。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| 语义折叠（Create+Destroy 同帧 → 抵消；Set+Set 同组件 → 只保留最后一个） | 折叠逻辑需要完整解析所有 op、构建中间状态、重新 emit——一个状态机。一旦折叠逻辑里有一个 corner case，跨帧 id 回收的正确性就会被破坏 |

### 2.7 ComponentRegistry 全局而非 per-World

**选择**：`ComponentRegistry.Shared` 进程级全局单例。

**为什么**：`Component<T>.ComponentType` 是泛型静态字段——泛型特化在 CLR 层面是 per-`T` 的，必须在进程内唯一。一旦 per-World，整个 `ComponentStore<T>`、`Signature`、edge cache、`FrameDelta` 的 component id 路径全部需要 World 上下文穿透。
假设引入世界级 id 映射表：replay 期间每个 op 都要查表做 id 转换——热路径上再加一次间接寻址。而纯字典映射失败也难排查。当前的单例做法省掉这一整层的复杂度——注册顺序确定性（启动一次性注册）在真实游戏中是自然成立的。

### 2.8 Query 两段式失效而非 per-filter 跟踪

**选择**：`archetypeCount` 粗扫 + per-matched-archetype `segmentCount` 细扫。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| Per-filter 增量失效（每个 query 只 track 自己的 matched archetype 列表） | 稳态下当前方案只是一次 `cmp`，0.3ns 就返回，与 per-filter 的 `cmp` 无差异。非稳态下 Refresh 的成本（1000 次 `ulong &` ≈ 250ns）比创建新 archetype 本身（~5000-10000ns）小两个数量级。在帧预算 16.7ms 里占 0.0015%。优化它是用代码复杂度换噪音级别的 CPU 时间 |

**结论**：两段式已经是最简最优解。per-filter 跟踪是一个假痛点。

### 2.9 Structural Change（Add/Set/Remove）的当前语义

**选择**：`World.Add<T>` 是 strict add：组件不存在时迁移到新增组件的 archetype，组件已存在时抛异常；`World.Set<T>` 是 strict set：组件不存在时抛异常；`World.Remove<T>` 在组件不存在时 no-op。

**为什么 Add 保持 strict**：`Add<T>` 与 `Set<T>` 分别表达"新增组件"和"写已有组件"，概念唯一。重复写已有组件必须走 `Set<T>`，否则同一事实存在两个写入口，调用方和 replay 日志都更难审计。历史记录中曾讨论过 Add-as-overwrite 的收敛问题（见 `kb-code-review-findings.md` B1/B4），但当前代码与回归测试 `Add_component_that_already_exists_throws` 以 strict Add 为准。

**性能影响**：`TryGetComponentIndex` 调用不是"多余防御"——Add 必须先判断组件是否已存在，已存在时 fail-fast，缺失时才走 edge cache + MoveEntity。这个检查是语义分支本身，不应为了热路径删除。

### 2.10 FrameDelta 不内置来源标识

**选择**：FrameDelta 不携带任何可序列化的来源指纹（host id / source id）。来源标识是传输层职责，由用户在 FrameDelta 外面包一层 Envelope。

**考虑过的替代方案**：

| 替代方案 | 为什么拒绝 |
|---------|-----------|
| 在 FrameDelta 里内置可序列化 sourceId | 传输层信封（frame number、ack 等）是网络游戏的必需品，不是可选项——Envelope 里多一个 `SourceHostId` 字段不构成额外代价。sourceId 语义（host id？player id？session id？）由具体网络架构决定，核心猜不准，硬编码反而限制灵活性。FrameDelta 是纯操作序列，混入传输层元数据违反概念唯一，且增加热路径序列化体积 |

**现状**：`CommandStream.Replay(delta, resolveSlots)` 由用户显式控制——默认不解析，对 own delta 传 `true`。详见 `kb-deferred-create-design.md` §决策 #5。

### 2.11 Change Tracking（Watch pull-event 模型）

**选择**：纯 pull-event 模型，两个入口（2026-11-30 前是三个）：

- `world.Watch<TComponent, TValue, THandler>(QueryDescription?)` → `ChangeWatch<TComponent, TValue, THandler>`：值变更追踪；观察整个组件即 `TValue = TComponent` + 恒等 `Project`。
- `world.Watch<THandler>(QueryDescription)` → `TransitionWatch<THandler>`：结构变更追踪。

**2026-11-30 合并**：原第三个入口 `Watch<TComponent, THandler>` → `ChangeWatch<TComponent, THandler>`（`IChangeHandler<TComponent>`）只是恒等投影，按"概念唯一"删除；这解除了 2026-10-05 Watch 简化（`08d507a`）时"保留公共 API"的范围限制。代价是调用方多写一次 `T` 与一个恒等 `Project`；不用默认接口方法桥接，因为经受约束 struct 调用的 DIM 可能装箱。两种 watch 的成员表示也统一为 `EntityVersionSet`（版本成员表，0 = 不在集合）。细节见 `kb-change-tracking.md` 决策 #9/#12/#13。

所有 Watch 类型遵循相同的两阶段模式：
1. `Snapshot(World)`：记录当前 world 状态的 baseline（按 entity.Id 的版本成员表 + 值数组）。
2. `Diff(World)`：重新扫描 world，对比 baseline，先收集所有 diff 到内部 buffer 再逐条回调 `IChangeHandler.OnChange` / `ITransitionHandler.OnChange`。

Watch 不向 World 注册、不拦截 `Set`/`Add`/`Remove`、不维护 per-type registry。每个 Watch 实例独立持有自己的 dense arrays，互不干扰。

**为什么替换旧 API 的拆分设计（TrackValueChanges + CreateDenseValueDiff + TrackTransitions）**：

旧架构有三条独立路径——`TrackValueChanges<T>()`（public boundary diff）、`CreateDenseValueDiff<TComponent,TValue,TProjector>()`（high-perf explicit shadow diff）、`TrackTransitions(QueryDescription)`（structure transitions）。三条路径各有不同的内部机制：shared registry vs per-handle dense shadow vs dispatch-based log。用户需要在两个 value diff API 之间做选择，且共享 registry 在 World 中添加了侵入式状态。Watch 模型将三者统一为同一模式（Snapshot + Diff），取消 world 注册、取消 dispatch、取消两套 value API 的冗余。旧文件（`SharedValueChanges.cs`、`TransitionLog.cs`、`ChangeTracker.cs`、`SharedTrackerRegistry.cs`、`DenseValueDiff.cs`、`IValueProjector.cs`、`IValueChangeSink.cs`、`IChangeQuery.cs`、`ValueChange.cs`、`Transition.cs`）全部删除，零兼容 shim。

**取舍**：Watch 模型将扫描成本完全放在 `Diff` 阶段（O(匹配实体数)），换取写入热路径零成本（`Set`/`Add`/`Remove` 无 watch 分支）。两阶段 buffer 机制确保 callback 安全（handler 可在回调中 mutate world），但增加一次内存拷贝。相比旧模型的 per-type shared registry + live dispatch，Watch 模型更简单、更可预测、零 world 侵入。

**考虑过的替代方案**：
| 替代方案 | 为什么拒绝 |
|---------|-----------|
| 把 watch 绑定到创建它的 World，Diff 不同 World 时抛错（2026-11-30 审阅提出） | Clone/Load 出的 World 之间按 `(Id, Version)` 做差分是合法用法；只在 XML 写明"不绑定" |
| push 式 event 回调（observer 模式，Set 时内联触发 handler） | handler 是任意用户代码，在 mutation 热路径执行→读 host-local 状态即破坏 §1.3 锁步；handler 分配破坏 §1.2 零 GC；且重复 FrameDelta 的 mutation 日志角色违反概念唯一 |
| GetForWrite\<T> 写变体 API | 新增 API 面，违反 YAGNI；Snapshot/Diff 已能捕获 `GetRef<T>` / chunk span 直接写，无需新写 API |
| world-shared per-component 注册表（旧 `SharedTrackerRegistry`） | Watch 不注册 World，允许多个 watch 同一组件独立消费、独立 baseline、互不干扰。旧架构的 shared per-type tracker 存在多 handle 共享同一个 `ChangeTracker<T>` 导致意外相互影响的问题（一个 handle 的 ClearAll 影响所有同类型 handle） |
| 保留旧 `TrackValueChanges` + `CreateDenseValueDiff` 并存 | 两个入口语义重叠（都是 value diff），强制用户做不必要的性能/便利权衡。统一为 `ChangeWatch` 消除选择负担 |
| per-chunk version counter（旧 `ChangeQuery` 的 `ModifiedChunks()` 机制） | 需要在 write 路径维护 per-chunk dirty version，且与 `TrackTransitions` 机制正交。Watch 的纯 Snapshot/Diff 方案不需要任何 write-time 维护 |
| net-value diff 自动取消（A→B→A） | 旧 `TrackValueChanges` 实现了自动 net diff 取消。Watch 模型不提供此功能——用户看到的 raw old/new 值是 snapshot 与 diff 时的对比结果。如果需要取消语义，用户自行在 handler 中处理。此决策是为了保持简单和可预测 |
| 世界级 transition dispatch（旧 `IChangeQuery.OnTransition` 机制） | World 在 Add/Remove/Destroy 时遍历所有注册的 `IChangeQuery` 并 dispatch transition。Watch 模型完全不做 dispatch——TransitionWatch 通过集合对比（Snapshot vs current）发现变化。这不仅消除了 World 中的 dispatch 遍历，还让 transition 发现与结构操作解除耦合 |

---

### 2.12 概念唯一收敛（2026-11-30 审阅，wave 1-3）

**结论**：同一事物只留一种表示；删除冗余本身就是收益（推翻 2026-10-15"冷路径重复缺乏收益证据就不改"的清单，见 `kb-changelog.md` 2026-11-30 两条）。每项的细节在模块页，这里只记"为什么是这样"：

| 决定 | 理由 | 详见 |
|---|---|---|
| 删除 `CommandStream.CreateMany` / `ICreateManyWriter` | 第二种创建方式 + 第二种 pending 表示（`CreateManyGroup`），还要两条 `Validate()` 覆盖不到的特殊拒绝；bulk `AllocateRows(n)` 让 chunk 布局随创建路径变化。consume 期 homogeneous run 已覆盖批量创建 | `kb-command-stream.md` |
| entity-id 模式构造时固定 | real-id wire 假设 batch 顺序 = 分配顺序，可变模式能录出副本无法 Replay 的帧；固定后该帧不可表示，混用特例全删 | `kb-deferred-create-design.md` 决策 #2 |
| real-id delta 不能 Replay 回 producer | producer 仍持有 reservation，原豁免让同一帧在 producer 上应用两次；producer 用 Submit | `kb-command-stream.md` |
| Replay 在目标 cell 内解析 Entity 字段 | 删除 per-op scratch/`fixed`/`try-finally`；代价是不可解析 placeholder 在写入后才抛（Replay 本非事务，`Validate` 预先拒绝） | `kb-command-stream.md` |
| 删除 `SubmitAndSnapshotAsync`/`IntoAsync` 与 `FrozenState`（第二轮） | 没有真实用户；稳态立即等待时不比 `SnapshotInto` + `Submit` 快；每次调用分配 Task；它逼着预算在动 allocator 前预检，牵出未解析 placeholder 的最大宽度计费和"placeholder 流产出 real-id delta"特例 | `kb-command-stream.md` |
| 删除 FrameDelta 预算预检（第二轮） | 没有 async 后，Snapshot 写出不动 World 也不动录制帧，超预算只需清空 target；每个 `Add*` 写前整条 op 检查一次即可。预检曾是写出逻辑的第二份拷贝（sink 抽象 + store 级累加 + 上界估算） | `kb-command-stream.md` |
| pending 组件录制时折叠（第二轮） | 带重复节点与删除标记的链要在物化、Clone、预检、解析、写出 5 处各做一次 last-wins 去重（写出期还是另一套 sort+dedup）；折叠后链上即最终值，各处直接遍历 | `kb-command-stream.md` |
| flat 存储以一段为上限 | 晋升只看增长目标、晋升只出一段，flat 因此恒不超过一段，使非空 chunk 行数序列只取决于当前行数与段容量（Submit/Replay/Clone/Load 一致）；只有空尾段个数取决于峰值 | `kb-chunk-storage.md` |
| 一种 chunk 表示：flat 是 chunk 0，零拷贝晋升（wave 2） | flat 不超过一段后，"flat"只是"只有一个 chunk"；`NonChunkedSegmentIndex(-1)`/`NonChunkedShape` 这类特殊值、晋升时的整块拷贝、flat/chunked 各写一遍的冷路径（扩容、Clone、compact、packed backup）都成了同一事实的第二种写法。热路径 `RemoveAt` 保留两半 | `kb-chunk-storage.md` |
| 删除 chunked 平坦实体缓存（wave 2） | 拼接数组是存储的派生副本，要 generation、失效点和并行发布锁；读者按 chunk 读即可（§4 有删除前的测量） | `kb-chunk-storage.md` §3.5 |
| `OrderByComponent` 相等键按 `Entity.Id`（wave 2） | 相等键的顺序原本取决于物理行序与排序算法，同一逻辑状态在源 World 与 Load 后的 World 上顺序不同；Id 是活实体的唯一键，加上它比较就是全序。降序 = 反转 comparison，`IComparer`/`Descending` 重载与 `ComparisonCache` 是同一能力的第二、三种写法 | `kb-core-ecs.md` |
| `ChunkView.TryGetSpan<T>` 取代 `TryGetComponentIndex<T>` + `UnsafeGetComponentSpanAt<T>`（wave 2） | 一个"取可选列"的能力只留一个入口，且列号不再能跨原型误用；`GetSpan` 两种模式都在 Release 不检查 | `kb-chunk-storage.md` §2.5 |
| 删除 Query 公开内省与 internal 冗余入口（wave 2） | `Query.RefreshCount`、`QueryDescription.RequiredTypes/ExcludedTypes/AnyTypes`（`IsExact` 改 internal）、`Query.Advanced`、`QueryCache.Create`/`MatchedArchetypes`、`QueryComponentSet` 相等成员只服务测试或重复了已有路径 | `kb-query-invalidation.md` |
| `ArrayGrowth` 是追加型缓冲唯一的增长策略（wave 2） | 十几处手写的"翻倍 + 魔数上限"是同一策略的多份拷贝；精确尺寸缓冲、`FrameDelta`、`FrameLookup` rehash 与 Archetype 存储刻意不用它 | `kb-core-ecs.md` 决策 |
| `chunkCapacity` → `initialArchetypeCapacity`（wave 2） | 名字诚实：它只是每个新原型预分配的行数，chunk 大小由组件大小决定。v5 字段字节不变 | `kb-chunk-storage.md` §2.2 |
| 一个 liveness 谓词、一个 `MoveEntity`、一个分配器 owner | 6 份 liveness 拷贝、3 份 moved-record 修正、不可达 try/catch（阻止内联）都是同一事实的多份实现 | `kb-core-ecs.md` |
| 并行 Query 按行分区 | view 是存储形状不是工作量；异常类型/上下文隔离不再随 CPU 数变化 | `kb-parallel-query.md` |
| 唯一的 checksum 入口 `World.Checksum()`/`CanonicalChecksum()` | `WorldSnapshot.Compute*` 静态方法是同一能力的第二个公开入口；两种 checksum 本身是两个概念（物理 vs 逻辑），保留 | `kb-snapshot-persistence.md` |
| 删除 `WorldStats`/`GetStats`、`ArchetypeInfo`、`EntityAccessor.Set`、`ComponentBucketQuery.TryGet/Count`、`FrameDelta.FromWire/HasEntity`、`EntitySlot.HasValue` | 都是已有成员的第二种表示（`EntityCount`、`Components`、可写 `Get` 引用、`Get(key, default)`、`Deserialize`、`Value != default`） | `kb-changelog.md` 2026-11-30 |

**明确未做**：不合并 `Checksum`/`CanonicalChecksum`（两个观察域）；不改名 `Snapshot`（`Compile→Snapshot` 是早先刻意的改名）；不删顺序 `ForEachChunk`（与并行版成对）；保留 `ComponentSchema.Export/Import`（所有者决定）；不动 v5 canonical 字节与 FrameDelta wire 格式；`FrameDelta.WriteDataUnsafe` 的内层 `Grow` 安全网在第二轮被带边界检查的 span 拷贝取代（越界同样抛异常，见 `kb-command-stream.md`）。wave 2 另外刻意保留：`Archetype.RemoveAt` 的 flat/chunked 两半（结构热路径，不加分支）；ComponentStore 的 Set-apply 循环与 `SetComponentAtFlat`/`GetColumnByteOffset`（Hero Movement 走的 Set 热路径，统一要每行多一个 `IsChunked` 分支和偏移读取，未经测量不改；2026-12-13 已经 A/B 与 Hero 门禁验证，连续 Set 复用 flat 列基址，删除这两个旧 helper，见 `kb-command-stream.md`）；`GetRecordFast` 不改名（XML 已写明真实合同，改名只换字面量）。

## 3. 常见误判优化

这些优化提案在初次接触代码时很自然会被想到——它们确实"听起来对"。但它们全都被评估过并被拒绝了。

### 3.1 "Query per-filter 增量失效"

**提案**：每个 query 自己 track matched archetype 列表，新 archetype 出现时只通知匹配上的 query，避免全局 mask-match 重扫。

**为什么不对**：稳态 = 一次 `cmp`（`archetypeCount == _lastCount`），已经是 per-filter 能做到的最优情况。非稳态 = mask-match 重扫成本 ≈ 250ns，是 archetype 创建成本的 2%。节省这 2% 要用一堆 event 通知 + per-query 列表维护换。

### 3.2 "查询结果 entity 列表跨帧缓存"

**提案**：同一个 query 帧间复用上一帧的 entity 列表，省掉重建。

**为什么不对**：(1) 需要 entity 列表的场景是冷路径——query 热路径是 `chunk.GetSpan<T>()`，完全不碰 entity 列表。(2) 帧间有 create/destroy/结构变更时缓存即失效，命中率在战斗帧可能不到 20%。(3) 失效检查需要遍历所有 matched archetype 比对各版本号——成本跟重建 entity 列表本身（n×8B Array.Copy 段内复制）在同一个量级。

### 3.3 "Entity 打包成 ulong"

**提案**：`Entity(ulong)` 代替 `Entity(int Id, int Version)`。

**为什么不对**：wire 上 placeholder `Entity(-1, seq)` 的 Version 是 seq 而非真实 version——必须独立编码。运行时 `IsAlive` / `TryGetLocation` 需频繁单独读 Version——打包后每次提取要多一个 `>> 32`。且两个 int 在 struct layout 里已经是紧凑的 8 字节——打包不省任何空间。

### 3.4 "把父子关系加回库里"

**提案**：重新提供内置 `Parent` 组件或层级表，让 query 或 `Destroy` 自动处理子实体。

**为什么不对**：§2.4 的扁平化正是为了让库不再拥有所有权语义。加回来会让级联、子树克隆和关系序列化重新进入 CommandStream、Snapshot 与 Replay 的合同。需要关系的应用用普通 `Entity` 字段加自己的索引即可，见 `kb-hierarchy-runtime.md`。

### 3.5 "统一 buffer——所有写入走 CommandStream"

**提案**：去掉 World 直写路径，全部写入进 CommandStream 缓冲，EndFrame 统一 Apply。

**为什么不对**：World 直写的精髓是一条指令到已知 offset——`archetype.WriteComponentRaw(colIdx, rowIdx, src)` → `Unsafe.CopyBlock`。加入缓冲后变成：Store → for-loop → Apply → CopyBlock。中间至少加 2x 工作量。而且直写是立即可见的——同一帧内写入后立刻可读。走缓冲意味着必须理解 "当前帧还没 Apply" 的隐式约束。双路径不是技术债——它们服务不同的场景：直写给单线程低延迟，CommandStream 给锁步可序列化。

### 3.6 "free-list 反向 HashSet 加速 EnsureReplayReservation"

**提案**：用 HashSet 做 O(1) free-list 存在性检查，替代当前 O(n) 线性扫描。

**为什么不加 HashSet**：正常 LIFO 命中栈顶已有 O(1) 快路径。集合只回答是否存在，不能消除中段查位置及保序搬移，反而使每次 push/pop 多维护一份状态。不能 swap-remove：剩余次序决定未来 id 及 canonical checksum（B5/B6）。

**2026-12-13 边界实测**：real-id 模式先一次性 Create N 个，再取消其中 K 个。Submit 的 `AlignCancelledBatchFreeListOrder` 逐个 `RepushFreeEntry`，若按创建序取消全部，反复移动栈底，最坏为二次时间。Replay 逐个 Reserve 后紧跟 Create 或 Release；若取消的是前 K 个，释放的 id 会挡在后续目标上方，`TryRemoveFromFreeList` 反复查找并左移。deferred 取消不预留、不发 Reserve/Release，无此成本。

- 一次性 Release 探针（`76ad3fc`，5700X3D，亲和性 0x5500，`DOTNET_TieredCompilation=0`，3 进程各预热 12 帧再取 15 帧中位数，报告三者中位数）。每帧录制销毁上帧存活者、创建 N 个空实体、按创建顺序取消前或后 ⌊N/10⌋ 个。`SnapshotInto` 后分别计源 Submit 和副本 Replay，末帧源/副本 `CanonicalChecksum` 相等。N=4096 时前/后两组 Submit 249/247 µs，Replay **1151/293 µs**；N=8192 时 Replay **3993/675 µs**。另测全量顺序取消 N=2048/4096/8192，Submit 2.23/9.14/36.22 ms。是定向压力样本，不代表普通创建或锁步帧。
- 若要优化，单测**批量取消对齐**和 **Replay 中段移除**；只有前者是纯批处理。必须保留同帧复用、stale version、其他 free id 的相对顺序和 Replay 失败时的部分施加语义。

### 3.7 "Signature 分配太多，用 interning 或 stackalloc"

**提案**：Create/Add/Remove 时 `new Signature(types)` 每次堆分配，用池化或 interning 消掉。

**为什么不对**：创建路径按泛型组件组合取得静态整数 ID，再命中当前 World 的 archetype 数组；每个 World 对该组合预热后，重复或跨 World 交替 `Create<T...>` 均零分配。Add/Remove 路径已有 edge cache——同一 archetype 迁移方向第二次命中缓存，零 `Signature.Add/Remove`。分配只发生在每 World 的首次组合创建、数组扩容和新的迁移方向冷启动；高 ID 组合的每 World 数组扩张取舍见 `kb-cache-optimization.md`。

### 3.8 "chunk swap-remove 对大组件的代价"

**提案**：按列独立索引避免删除时全量拷贝超大组件（如 Matrix4x4）。

**为什么不对**：Swap-remove 需要对每个组件列做一次拷贝。大组件 (256B) 比小组件 (8B) 慢 32x 是物理事实，但要消除它就需要每个组件列独立维护自己的 swap 逻辑——本质是引入 sparse set 混搭。这会炸掉当前 "列偏移 = _columnByteOffsets[col] + row × _elementSizes[col]" 的简单公式，把整个存储层复杂度推高且 query 路径要承受分散访问的额外 cache miss。不值得。

### 3.9 "拆分热路径类型用 abstract + override"

**提案**：把 CommandStream 这种"按 mode 行为不同"的热路径类型，拆为 `public abstract class Base` + 多个 `public sealed class Sub : Base`，用 `abstract` 方法 + `override` 实现特化。

**为什么不对**：在 .NET 8 上，generic virtual 方法（`Add<T>` / `Set<T>` / `Remove<T>`）**不**被 JIT 可靠 devirtualize，即使 receiver 静态类型是 sealed 子类。每次调用付虚表查证 + 阻止 inline。CommandStream 拆分时实测 HeroComing.Perf regression ~10%（Movement 1917→1737，Attack 1205→1063）。详见 `kb-code-review-findings.md` CS9。

**正确做法**：Base class 只提供 `protected *Core()` helper 方法（无同步），子类直接从自己的 `public` 非虚拟方法调用。比起 `abstract`+`override` 快 7-8%（去掉了虚表查证和 mode flag 分支判断）。Base class 不公开不抛出——调用方在编译时就无法通过基类引用调用 mutator，把运行时的 `NotSupportedException` 变成了编译错误。

**判定标准**：在 ECS 热路径（每帧调用几千次的 API）上，绝对不要用 abstract+override。Base class 上的公共 mutator 要么是合法（Submit / Snapshot / Clear / Replay），要么不存在（Create / Add / Set 等不暴露）。在 base class 内部递归调 *Core helper 而不是公共 mutator。

### 3.10 "push 式 event 回调 / inline observer"

**提案**：`world.OnChange<T>(handler)`，Set/Add/Remove 时内联触发 handler，让用户"注册 event 直接用"。

**为什么不对**：(1) handler 是任意用户代码，在 mutation 热路径执行——读 `DateTime.Now` 等 host-local 状态立即破坏 §1.3 锁步确定性。(2) handler 分配（closure/LINQ/lambda）破坏 §1.2 热路径零 GC。(3) 概念唯一：FrameDelta 已是 CommandStream 路径 mutation 的完整日志（World 直写不经过它，见 §3.13），"组件被 Add 了"已被表示为 delta 里那条 Add op，再建一套并行回调通知是同一事实的两个表示。(4) 对渲染层这个主要场景反而更差：回调在逻辑更新中途触发（entity 可能下一行就 destroy），必须排队留到渲染阶段处理=重新发明轮询；且散落回调 cache 敌友性差于批量 chunk 遍历。

**正确做法**：pull 式 Watch——调用方显式 `Snapshot(World)`，需要时 `Diff(World)` 批量扫描并在收集完成后回调。World mutation 热路径不注册 observer、不 bump watch 状态。详见 `kb-change-tracking.md`。

### 3.11 "防御性检查删掉，Release 模式全速跑"

**错误提案**：不区分层次，把所有检查一律改成 DEBUG-only；或者反过来，因“安全”在 record、preflight、apply 每层重复读取同一 World 状态。

**当前分层**：

- public `Get/GetRef/Add/Set/Remove/Destroy/RestoreState` 保留 Release fail-fast；这些入口直接面对用户 handle/生命周期，不能依赖隐藏前置条件。
- `Unsafe*` API 通过名字和 XML 把前置条件交给调用方，Release 故意不重复验证。
- internal hot helper 只有在同一控制流的前序阶段已经建立不变量时才可减少检查。例如 `GetRecordFast` 仍检查 disposed/id range，但 version/occupied 由 consume-time prune 保证。
- 便宜的本地分类检查与读取 World 状态的安全检查不是一类；是否重复必须沿数据流逐项证明。

**2026-07-15 反例**：CommandStream record 的 `World.IsAlive` 与所有消费入口的 `PruneStaleCommands(world)` 重复。删除 record-time World read、把存活语义统一到 consume 后，`existing-set` 三次中位数提升 6.5%，stale/ID-reuse/Submit→Replay 回归全过。说明“所有防御检查都零成本”同样是错误的绝对结论。

**判定标准**：先说明检查保护的时间点和失败模式，再找是否已有更晚的统一裁决；只有正确性测试、确定性测试与独占 Release A/B 同时通过才删除。不能从一个已证实冗余的检查推广到所有公共边界。

### 3.12 "Typed ref Query / `IForEach<T1,T2,...>` 能显著提高 Query 上限"

**提案**：给 `Query` 增加 typed entity ref loop / `IForEach<T1,T2,...>` 风格 API，由库内部用 `MemoryMarshal.GetReference` + `Unsafe.Add` 跳过每实体 `Span<T>` bounds check，例如 `query.ForEachRef<Position, Velocity, TJob>(ref job)`。

**为什么看起来对**：单独 microbench 中，内部 typed-ref loop 确实能打赢天真的 `span[row]` 写法；如果用户反复写 `pos[row] = new(... pos[row] ... vel[row] ...)`，去掉重复索引和 bounds check 会有明显收益。

**代表性验证（2026-07-09）**：补了 query-pressure 三方对比，要求 MiniArch 最优 API 必须比 Arch/Friflo 最优 API 高 **≥10%** 才有公共 API 价值。命令：`dotnet run -c Release --project tests/MiniArch.Benchmarks -- query-pressure --entity-count 100000 --duration 5 --warmup 1 --repetitions 3`（2026-11-30 核对：仓库历史里的 `MiniArch.Benchmarks` 从未有 `query-pressure` 分派，这组数字无法用当前仓库复现，只作历史记录；重新验证时用 `throughput` / `FrifloGameScenarios.Perf` 另写 harness）。

| 场景 | Mini typed-ref | Mini span-opt | 对手最优 | 结论 |
|---|---:|---:|---:|---|
| 2 comp write (`Position += Velocity`) | 9023 ops/s | 8692 ops/s | Arch span-opt 8976 / Friflo manual-ref 8934 | typed-ref 只比对手最优高约 0.5–1.0% |
| 3 comp write (`Position += Velocity; Health++`) | 6581 ops/s | 6586 ops/s | Friflo manual-ref 6631 | typed-ref 比对手最优低约 0.8% |

HeroComing.Perf 真实场景也验证过：把同一机制试套到 `CollisionSystem.ProcessGroup` / `CollectGroups` 后，Attack 没有提升，甚至偏低。原因是 Hero pipeline 的瓶颈在 rule/effect dispatch、dictionary、filter、CommandStream 记录，而不是 query span bounds check；1000 entity 规模下 query 权重太低。

**为什么拒绝**：
1. 高质量用户写法 `ref var p = ref positions[row]; var v = velocities[row]; ...` 已经接近上限。
2. Arch/Friflo 也暴露 `Span<T>`，高级用户同样能用 `MemoryMarshal.GetReference` + `Unsafe.Add` 写到 manual-ref ceiling；这不是 miniArch 独占优势。
3. `IForEach<T1,T2,...>` API 会按 arity 膨胀，要求用户为每个组件组合写 job struct，增加公共边界和维护成本。
4. 实测没有达到 ≥10% 竞争优势，收益不足以支付 API 复杂度。

**结论**：不做 typed span wrapper、typed entity ref loop、`IForEach<T1,T2,...>` Query 家族。未来若重新提出，必须先用代表性 query-pressure benchmark 证明：MiniArch 新 API 相比 Arch/Friflo 最优写法稳定高 **≥10%**，且至少一个真实场景能吃到收益。microbench 或只打赢天真 span 写法不算证据。

### 3.13 "给 FrameDelta 生成 reverse delta 做回滚/撤销"

**提案**：Replay/Submit 一帧时顺手产出逆向 delta，回滚时 Replay 它，让回滚代价随变更量增长，而不是随 World 大小增长。

**结论**：当前模型下做不到"轻易"。正向 Replay 只要求每条 op 是确定性函数；逆向要求它在**可观察状态**上可逆。逆向所需的额外信息 = 正向擦除的信息 ∩ 可观察状态，而当前两者都很大：

| 擦除点 | 位置 | 逆向为什么缺信息 |
|---|---|---|
| 值被覆盖或丢弃 | `ApplyRawSet`、`RemoveComponent`（原 `RemoveBoxed`）、`KillEntityRecord` | delta 只带新值；旧值、被删组件和被销毁实体的整行数据只存在于 apply 前的 World |
| 隐式效果 | 层级时代的级联（`CollectDestroySubtree`）与隐式解除旧父已随 2026-10-10 扁平化移除；现存批量路径 `World.Destroy(ReadOnlySpan<Entity>)`／`Destroy(in QueryDescription)` 仍一次改 N 行（`Archetype.ResetCount()`/`CompactRemoveRows`），且不经过 wire | 1 条调用产生 N 个效果，逐条 op 的 wire 里没有这些效果 |
| 条件 no-op | Replay 的 Destroy 先判 `IsAlive`；`Remove` 目标无该组件时静默返回（`World.StructuralChange`） | delta 不说明效果是否真的发生 |
| 物理行序可观察 | `Archetype.RemoveAt` swap-remove、`CompactRemoveRows` hole-fill；Query 顺序契约 = 存储顺序 | 语义级"重建实体"会 append 到末尾，行序不同 → 重模拟分叉；必须记录 row 并做反向 swap |
| 分配器历史 | LIFO free-list、`RepushFreeEntry`/`TryRemoveFromFreeList` 从中段移动、version++ | 逆向要 version--、按原位置插回；canonical 观察全部 slot version 与 free-list 顺序 |
| version／时间线单调性被当作惰性失效 | `KillEntityRecords` 递增 slot version，`IsAlive` 靠版本比对过滤墓碑（`World.EntityLifecycle`）；`World.RestoreState` 递增 `CommandTimeline`，`CommandStream.ThrowIfStaleFrame` 拒绝回滚前录制的帧（`kb-command-stream.md`） | version／时间线回退会让墓碑与旧帧复活；这是 CommandStream 回滚/排空合同的根因，也说明回滚只能走显式 epoch，而不是“撤销版本号” |
| 不是唯一写入通道 | World 直写 `Set`/`GetRef`/span（§2.5） | FrameDelta 不等于一帧的完整状态转移 |
| world-agnostic 与 world-bound | placeholder 在各 replica 本地解析；旧值只存在于目标 World | reverse 只能由目标 World 在 apply 时生成，是另一种产物（undo journal），不是 FrameDelta |

历史：2026-04-12 曾实现 `ReplayWithReverse`/`Rewind`（8e3c2ea），只恢复 entity 级公开状态；2026-05-25 随 FrameDelta 统一时删除（6692654）。之后 Query 顺序契约（2026-07）和 v5 canonical（free-list 顺序、全部 slot version）把物理历史纳入了可观察状态，语义级 reverse 已不足以对拍。2026-10-10 扁平化移除内置层级（393ca72）：级联与隐式解除旧父不再是擦除点，本表其余各行在当前 HEAD 上仍然成立。

**要"轻易"支持，模型需要的变化**（缺任何一条，都会退化成"把存储引擎镜像实现一遍"）：

1. 区分逻辑状态与表示：可观察状态只包含 slot/version、(entity, type)→值、allocator 与 free-list 顺序；行序、segment、容量和各类缓存要么是逻辑状态的纯函数（history-independent），要么明确声明不可观察。
2. 闭合的可逆微操作集：所有公共操作和批量优化都编译成带 witness 的可逆原语（slot 分配/回收、row append/swap-remove、cell write）；逆向 = 日志倒序、逐条取逆。
3. 单一写入通道：直写 span 需要写屏障（写意图 API，或 chunk 级 before-image）。
4. 时间线 epoch：handle 持有方能检测到回退；不再依赖 version 单调性做惰性失效。（2026-10-10 已有帧级实现：`World.CommandTimeline` + `CommandStream.ThrowIfStaleFrame`；非 CommandStream 的持有方仍无守卫。）

**替代方向**：如果目标只是"回滚代价与变更量成正比"，改动更小的做法是把存储改成定长页，按 epoch 写时复制、首次写入时保存页的 before-image（相当于增量版 `CaptureState`）。这一个机制同时覆盖直写、批量优化和物理布局，字节级恢复也满足现有确定性契约。前提是先证明目标 workload 每帧的脏数据远小于 World：移动类系统每帧改写大部分 Position 时，现有 `CaptureState` 的整块 memcpy 已接近最优——**前提是拷贝量 ≈ 活数据**。2026-11-30 前这个前提不成立：`CaptureState` 按容量拷贝（flat 整块 `_data`、chunked 每段完整 `Entities/Data` 含尾部空段），而 Restore 只读前 `count` 行，原型容量又从不收缩。同日已改为只拷活行的 packed backup（见 §4 与 `kb-code-review-findings.md` 2026-11-30 条）；剩余成本主要是 O(slot) 的 records 拷贝。

**当前做法**：回滚用 `CaptureState/RestoreState`（见 `kb-snapshot-persistence.md`），并遵守 CommandStream 排空合同。

---

### 3.14 "Submit 直接 Replay 自己的 delta，只留一条施加路径"

**提案**：Submit = 编码成 FrameDelta + Replay。这样 Submit 与 Replay 天然一致，`ApplyPrepared`、Set location cache、同构 run 物化都可以删掉。

**为什么看起来对**：Submit 与 Replay 必须演化出相同的 free-list 与行布局，两套施加代码是 B1–B6 这类不一致 bug 的来源。

**为什么不对（现在）**：今天的 Replay 是逐 op 解释器（varint 解码 + 每 op 查位置 + 原始字节拷贝），编码本身也不便宜。2026-11-30 稳态 lab：10k Set 帧 Submit 66 µs，`SnapshotInto + Clear + Replay` 339 µs（5.1×）；2k Create×4 帧 131 vs 538 µs（4.1×）。照搬会让单机路径慢 4–5 倍。

**结论**：方向留在 §4（先把 Replay 改成批量施加，再让两者共用施加逻辑），不做"Submit 走现有 Replay"。数据见 `kb-command-stream.md`“2026-11-30 稳态 consume 路径对照”。

## 4. 真正的待办项

没有已获证据支持的“大重构”待办。O1-O5 已评估并解决或拒绝：

- O4（FrozenState 字段对调）→ 已完成，后又随 async API 一起删除（2026-11-30）：帧状态直接是 `CommandStream` 字段，不再有换出/回收。
- O1/O3/O5 → 已评估，不值得做（见 §3.1、§3.6、§3.8）
- O2 → 已有每 World Create archetype 缓存 + edge cache 解决（见 §3.7）

**2026-11-30 审阅：有测量证据的候选**（都动 `src/MiniArch`，实施前须跑 Hero 门禁；Checksum/chunked query 不在 Hero 覆盖内，需另补基准。回滚两行已实施，用 `tools/perf/RollbackState.Perf` 度量）：

| 候选 | 证据（scratch probe，Release，本机噪声约 ±30%） | 约束检查 |
|---|---|---|
| ✅ 已实施：`CaptureState` 只拷活行（flat 与 chunked 统一为一种 packed backup） | `RollbackState.Perf` 改前→改后 capture µs：steady 100k 168→88；flat 原型峰值 60k 后 1k 活 86→30；chunked 原型峰值 400k 后 1k 活 1311→191。steady 1k 不变（1.1） | 死行不可观察；与 canonical 字节无关 |
| ✅ 已实施：`RestoreState` 去掉 `RecalculateReservedCount()`，直接置 0 | 与上行合计 capture+restore：steady 100k 310→176 µs；chunked 峰值场景 1847→418 µs | 见 `kb-code-review-findings.md` 非 bug 表 |
| ✅ 已实施（wave 2，`3111d75`）：删除 chunked 平坦实体缓存（`_cachedFlatEntities` + generation + 锁），实体枚举改按 chunk | 删除前 probe：1M 实体 chunked 原型每帧 1 次 Create+Destroy 后 `foreach (var e in query)`：1582 µs vs 静态 939 µs；按 chunk 遍历稳定约 430 µs。这组数字来自 scratch probe（不在仓库内）；改后 A/B 见 `kb-changelog.md` wave 2/3 条目：S1 纯迭代持平、S13 +9%、稀疏 Destroy 快约 6 倍且 0 B | 段顺序 = 缓存拼接顺序，Query 顺序契约不变；同时删掉一份派生状态与并行发布锁 |
| ✅ 已实施：Checksum/CanonicalChecksum/Save 调用期独占 16 KiB 缓冲 sink | 10k 顺序 ID：Checksum 1893 → 549 µs，CanonicalChecksum 2108 → 784 µs，Save 969 → 669 µs，v5 与校验值不变 | `kb-snapshot-persistence.md`（另有保行序的 checkpoint v1，不改变 v5） |
| ✅ 已实施（2026-12-01）：`FrameDelta.Validate` 复用集合（`[ThreadStatic]` 租借 4 个 `HashSet<Entity>`，Create 去重 ≤32 组件用 `stackalloc`）+ Add/Set/Remove 内联热路径 + 按 id 的组件大小数组 | 改前：8 op 每次 1.8 KB，512 op 每次约 91 KB；10k Set 帧 482 µs、2k Create×4 帧 508 µs（每次约 958 KB）、10k Add/Remove 帧 392 µs。改后 87 / 168 / 97 µs，稳态 0 B（`Validate_does_not_allocate_in_steady_state`） | 无回调、不重入；超过 16k 条目的集合不缓存；错误消息不变 |
| ✅ 已实施（2026-12-02）：`Validate` 的 4 个 `HashSet<Entity>` 合成一张 `Dictionary<Entity, byte>` 状态表（生命周期 2 位 + Destroyed 标志），Add/Set 热路径用局部状态标志并对连续相同 (type, size) 只查一次 | 10k Set 帧 Validate 86 → 58 µs，setmix 104 → 67，2k Create×6 214 → 166，Create×2 136 → 96；稳态 0 B。细节见 `kb-command-stream.md`“第三轮” | 报错先后与消息不变；Created ⊂ Terminal 的重复表示删除 |
| ✅ 已实施（2026-12-01）：`FrameDelta` 解码器重写（局部 `pos`、≤4 字节 varint 展开快路径、按值收 `pos` 的静态慢路径、异常移出热路径、扫描移出 `try`） | `Deserialize` 10k Set / 2k Create / 10k Add/Remove 帧 142→40、92→26、129→37 µs；Replay 耗时降 16–44%。细节与 JIT 坑点见 `kb-command-stream.md` 2026-12-01 段 | wire 格式不变，畸形输入抛同类异常、同样消息（byte oracle 4800 帧 0 差异） |
| ✅ 逐 op 部分已实施（2026-12-01 ReplayCore 重排）；两遍式批量施加不做 | 重排后 10k Set 帧 Replay ~190 → ~75–86 µs（Submit 25.5），2k Create×4 帧 ~213 → ~96 µs（Submit 55），Add/Remove 帧 344 → 299 µs。剩余差距主要是解码本身：同循环 decode-only 直接测量约 45 µs（每个 Set op 4 个 varint），由 wire 格式决定；施加部分提升列基址后约 23 µs，接近 Submit 整体。两遍式（先把连续 Set 解码进 run 缓冲再批量施加）实测反而慢 43–56%（10k Set 帧 113–126 vs 79–80 µs）：单遍循环已让施加与下一个 op 的解码重叠；它还会让解码错误在 run 内的施加之前抛出、改变部分施加点。做法与数字见 `kb-command-stream.md` “2026-12-01 ReplayCore 重排” | wire 格式不变，旧 delta 仍须可 Replay；real-id 模式的 Reserve 顺序与 free-list 演化必须和 Submit 结构上一致（`kb-command-stream.md`） |

当前明确残留是 Replay 无通用事务回滚；它是接受的 P2 边界，不应被文档成“已完全修复”。后续优化仍必须按 workload 重新举证，不能把本页历史拒绝当永久真理。

---

## 认知模型

- 理解 miniArch 的最佳隐喻：**一张 entity→location 的扁平数组 + 按组件集合分组的密集列存 + 一套延迟命令录制器**。所有功能都是这三个原语的组合。
- 三个基础约束（§1）是所有设计的根因。在读任何单个子系统的决策（§2）时，追溯它回到哪条约束。
- 常见误判优化（§3）之所以看起来对，是因为没做"回到约束"这一步。每个条目追溯到基础约束就能看出为什么是误判。

## 入口

- 新人：本文档 → `kb-architecture-review.md`（全局审视）→ 按 `INDEX.md` 路标进入各子模块
- 在想"能不能改成 X"之前：查本文档 §2 和 §3，看是否已被评估
- 提出新方案前：检查方案是否同时满足 §1 的三条约束

## 坑点

- 最大的坑：不清楚约束就提优化——回头看 §1 再动手
- 这个文档的"为什么拒绝"只记录了当时考虑过的理由。如果游戏场景的假设变了（比如不再做 lockstep），那么某条约束不成立，对应的设计就可能需要重新评估——但这必须显式确认约束变化为前提
