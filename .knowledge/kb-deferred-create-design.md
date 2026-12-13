---
title: Deferred Create — Multi-Host Lockstep Design
module: MiniArch.Core CommandStream
description: CommandStream 构造参数 deferredEntities 固定 Create/Clone 走 placeholder（多 host lockstep）还是 immediate real id（单机/权威服务器）。Snapshot 按该模式输出 placeholder delta 或 real-id delta（权威服务器用 real-id stream 的 SnapshotInto + Submit）。
updated: 2026-12-13
---

# Deferred Create — Multi-Host Lockstep Design

## 这个模块是干什么的

- 解决**多个 host 各自独立 World** 在帧同步（lockstep）下 Create/Clone 时 id 撞车的问题；`Clone(Entity)` 现在只复制该实体的组件，不再扩展为子树（迁移见 `kb-hierarchy-runtime.md`）
- 通过构造参数 `new CommandStream(world, deferredEntities: ...)` 控制 `Create()`/`Clone()` 的行为，**模式在 stream 生命周期内固定**（2026-11-30 起；旧的可写 `DeferredEntities` 属性已删除）：
  - `false`（默认）：立即从 World 分配 real id（单机快路径）
  - `true`：返回 placeholder `Entity(-1, seq)`，不碰任何 World（多 host lockstep）
- 这个模块**不负责**：
  - ~~跨网络传输~~ → 传输层未实现（`socket.Send` 是伪代码），见 `kb-lockstep-playbook.md` "尚未解决的网络问题"
  - ~~序列化协议~~ → **已实现**，见 `kb-command-stream.md` 的 "FrameDelta 结构与预算边界" 段（`AsSpan()` / `new FrameDelta()` + `Deserialize(wire)` 开箱即用；静态 `FromWire` 已删除）
  - host 间的时序协调（lockstep 框架的事）→ **端到端指南**见 `kb-lockstep-playbook.md`
  - 跨帧的 entity 引用走真实 Entity ID（见下方 EntitySlot / `Track()` 节）

## 要应对的游戏用户场景

### 场景 A：纯单机游戏

- `new CommandStream(world)`（`deferredEntities: false`，默认）
- `stream.Create()` 立刻 reserve real id，`stream.Submit()` materialize 进 world
- Submit 是快路径：不走 delta 序列化/解码

### 场景 B：帧同步（lockstep）多人游戏

- N 个 host 对等，每个 host 拥有**独立的 World**，id 分配器互不同步
- 每个 host 用 `new CommandStream(world, deferredEntities: true)`
- 每帧流程：
  1. 每个 host 在自己的 CommandStream 里 record 命令（Create 返回 placeholder）
  2. 每个 host 调 `stream.Snapshot()` 把 record 转成 **placeholder delta**（不碰 World id allocator）
  3. `stream.Clear()` 清空 record（relay-only：不本地 apply）
  4. 每个 host 收集齐本帧所有 N 个 delta（包括自己的）
  5. 每个 host **按固定 host 顺序**串行 replay 这 N 个 delta 到本地 World
  6. 所有 host 的本地 World 最终状态等价（**且同一个 entity 在不同 host 上的 id 数值相同**——allocator 由 replay 序列同步驱动）
- **关键要求**：delta 里刚创建的 entity 必须用 placeholder（`Entity(-1, seq)`），因为 record 阶段不能跨 host 分配 id。但 replay 后所有 host 的 allocator 状态一致，真实 ID 跨 host 相同。

### 场景 C：权威服务器 + 镜像客户端

- 服务器用 real-id stream（`new CommandStream(world)`）：每帧 `SnapshotInto(delta)` 得到 **real-id delta**，再 `Submit()` 应用到本地 World，delta 转发给镜像客户端（2026-11-30 前用 `SubmitAndSnapshotAsync` 在后台线程生成 delta，该 API 已删除，见 `kb-command-stream.md`）
- 客户端必须从相同初态或保留物理行序的 `LoadCheckpoint` 起完整重放，以保持 id allocator 同步（见 `kb-lockstep-playbook.md`）
- 服务器**不能**把自己的 real-id delta Replay 回自己的 World（它仍持有这些 reservation，2026-11-30 起在任何 mutation 前被拒绝）；自身状态用 `Submit` 推进

## 已完成

### deferredEntities 模式设计（构造时固定）

| 组件 | `deferredEntities: false`（默认） | `deferredEntities: true` |
|---|---|---|
| `Create()` | `CreateCore()` → `ReserveReal(index)` | `CreateCore()` → placeholder `Entity(-1, seq)` |
| `Clone()` | 同 `Create()`，real id clone | 同 `Create()`，placeholder |
| `Snapshot()` / `SnapshotInto()` | real-id delta（帧内只有 real id，无需 resolve） | placeholder delta（帧内只有 placeholder） |
| `Submit()` | 两种模式都正常工作（resolve → materialize） | |

`CreateCore()` 读 `readonly _deferredEntities`。deferred 的 seq 就是本帧 pending batch 下标，取消只做标记、不复用下标。`DeferredIndex` 检查模式、Id 必须为 -1、本帧 seq 范围与取消标记；Submit 的 `_resolveMap` 只写本帧前缀，取消位填 `Entity(-1, -1)`。

### 已删除的 API

- ~~可写属性 `CommandStream.DeferredEntities`~~ — 2026-11-30 删除，改为构造参数。可变模式允许一帧混用两种 create，而 real-id wire 假设 batch 顺序 == source 分配顺序，混用帧会产出副本无法 Replay 的 delta；固定模式使这种帧不可表示，相关的 `ThrowIfSnapshotHasImmediateEntities` 等特例一并删除。
- ~~`CreateMany` / `ICreateManyWriter<...>`~~ — 2026-11-30 删除，用连续 `Create()` + `Add<T>()`。
- ~~`CreateImmediate()`~~ — 已删除。`deferredEntities: false` 时 `Create()` 就是 immediate。
- ~~`CloneImmediate()`~~ — 已删除。`deferredEntities: false` 时 `Clone()` 就是 immediate。
- ~~`CloneConcurrentImmediate()`~~ — 死代码，随 `CloneImmediate` 一起删除。
- ~~`ICommandRecorder.CreateImmediate()`~~ / ~~`CloneImmediate()`~~ — 接口同步移除。

### Producer 端实现（CommandStream.cs）

- `Snapshot()` = `new FrameDelta()` + `SnapshotInto(delta)`；`SnapshotInto` 是唯一实现：stale 检查 → `PrepareStores` → `PreflightEntityReferences` → `target.Clear()` → `EnsureCapacity(hint)` → `EmitPrepared(target)`（超预算在写出期抛，target 被清空）。
- pending 实体由 `EmitPendingEntities` 写出：placeholder 模式先写全部 Reserve 再写全部 Create，跳过 cancelled 的（不 emit 任何 op）；real-id 模式逐实体写 `Reserve + Create`，cancelled 的写 Reserve+Release
- `Submit()` 仍然调 `ResolveDeferredCreates()`——两种模式下 Submit 都正确

### Consumer 端实现（World.cs ReplayCore）

- `_replayPlaceholderMap`：`Entity[]` 按 placeholder seq 索引，存储 `seq → local real` 映射
- **每帧 `mapLen = 0` 重置**：防止上一帧的 stale mapping 泄漏到当前帧。`EnsurePlaceholderMap` 在首次 Reserve 时重新初始化所有 slot 为 `Entity(-1, -1)` sentinel
- `ResolveReplayEntity(wireEntity, map, mapLen)`：`Id >= 0` 直接用（real-id delta）；`Id < 0` 查 map + bounds check（placeholder delta）
- `Reserve` op with `Id < 0`：`World.ReserveEntity()`（原 `ReserveDeferredEntityUnsafe`）分配 local id + 写入 map；`Id >= 0` 走 `EnsureReplayReservation`（只接受匹配 free slot 或紧邻 fresh slot）
- 所有其他 op（Create/Add/Set/Destroy/...）的 entity 参数都走 `ResolveReplayEntity`；Destroy 为 `DestroyIfAlive`
- 无预扫描：`PreScanForCapacity` 已于 2026-11-30 删除，entity 存储按倍增增长
- 公开入口是 `CommandStream.Replay(FrameDelta, bool resolveSlots)`；`World.Replay` 已不是公开 API，内部落到 `World.ReplayCore`。用户侧占位符解析用 `CommandStream.Track()` 拿 `EntitySlot`（`World.TryResolvePlaceholder` 是 internal，仅测试可见）

### 历史 commit（已合入 main）

| Commit | 改动 |
|---|---|
| `882f76a` | 引入 deferred `Create()` / `Clone()`（返回 placeholder）。后被改为 flag 控制。 |
| `83de7d8` | `Id < 0` 短路优化 resolveMap 查找。 |
| `91d1d35` | resolveMap 从 `Dictionary<Entity, Entity>` 改为 `Entity[]` 按 seq 索引。 |
| `024de01` | `Clear` 自给自足（覆盖 Submit 异常路径的 id leak）。 |
| `d45514d` | `CommandStream.Clear` 改 public，支持中继模式。 |

### (已移除公共 API) TryResolvePlaceholder — 改用 EntitySlot

> **2026-07-04 更新**：`World.TryResolvePlaceholder()` 已改为 `internal`，不再暴露为公共 API。
> 使用 `EntitySlot` + `CommandStream.Track()` 代替手动解析。详见 `EntitySlot` 节。

**遗留设计说明**（仅供内部实现参考）：

**问题**：replay 后用户只有 `Entity(-1, seq)`，不知道它在本地 world 里变成了哪个 real entity。

**方案**：`World.ReplayCore()` 填充内部 `_replayPlaceholderMap`，`TryResolvePlaceholder()` 查询此映射：

```csharp
// 只对本帧有效（internal，仅 CommandStream 内部使用）
internal bool TryResolvePlaceholder(Entity placeholder, out Entity real);
```

**⚠️ 关键约束**：`TryResolvePlaceholder` 只解析**最近一次 `ReplayCore()` 产生的占位符**。下一个 `ReplayCore()` 会覆盖内部映射表，
同一个 `Entity(-1, seq)` 会解析到不同的实体或失败。

## 决策

### 决策 #1：权威服务器怎么同时 apply 与产出 real-id delta？

**已定（2026-11-30 改）**：real-id stream 上 `SnapshotInto(delta)` 再 `Submit()`。原 `SubmitAndSnapshotAsync` 在后台线程生成 delta，且无论构造模式都输出 real-id delta；它已随 `FrozenState` 删除（理由与稳态测量见 `kb-command-stream.md`）。因此 placeholder stream 不再能产出 real-id delta：多 host lockstep 用 `deferredEntities: true` 的 stream 调 `Snapshot()`，权威服务器用 real-id stream。

### 决策 #2：一帧内 immediate 与 placeholder create 不共存（2026-11-30 改为构造时固定）

**已定**：模式是构造参数，一帧不可能混用。原方案是可写属性 + `Snapshot()` 运行期检测 `Id >= 0` 的 batch entity 并抛异常；该方案只守住 placeholder 输出，real-id 输出的混用帧仍能产出副本无法 Replay 的 delta（审阅 C4 已复现）。固定模式后这类帧不可表示，运行期检测与对应的三个混用模式 BUG 测试一并删除。

### 决策 #3：跨帧引用真实 Entity ID

**已定**：`Resolve()` 返回的是真实 Entity ID。由于 allocator 由 replay 序列唯一驱动（所有 host replay 相同的 Reserve/Create/Release/Destroy 序列），**真实 Entity ID 跨 host 一致**，可以直接存组件跨帧使用。不需要保留 placeholder 或 mapping。

```csharp
var slot = stream.Track(placeholder);   // Submit/Snapshot 前注册
stream.Replay(delta, resolveSlots: true);
var real = slot.Value;                  // real 在 host A/B/C 上都是 Entity(3, 1)
{
    // 可以存到组件里，下帧拿出来用
    world.Set(foo, new Bar { Target = real });
}
```

### 决策 #4：replay 端 placeholder→local real 映射的数据结构

**已定**：`Entity[]` 按 seq 索引。每帧 `mapLen = 0` 重置，`EnsurePlaceholderMap` lazy 扩容 + 初始化 sentinel。`TryResolvePlaceholder` 直接查询此内部映射。

### 决策 #5：FrameDelta 不内置可序列化来源标识

**已定**：FrameDelta 不携带任何可序列化的来源指纹（host id / source id / fingerprint）。来源标识是传输层职责，由用户在 FrameDelta 外面包一层 Envelope 实现。

**理由**：
- 没有任何真实网络游戏只传裸 FrameDelta——传输层信封（frame number、ack 等）是必需品，不是可选项。Envelope 里多一个 `SourceHostId` 字段不构成额外代价。
- sourceId 的语义（host id？player id？session id？）由具体网络架构决定，ECS 核心猜不准，硬编码反而限制灵活性。
- FrameDelta 是纯操作序列；混入传输层元数据违反概念唯一。
- 序列化体积增加是热路径代价，对 ECS 核心（EntitySlot resolve 只需 own/peer 二分）零收益。

**现状**：`CommandStream.Replay(delta, resolveSlots)` 由用户显式控制是否解析 tracked slots。默认 `false`（不解析），用户在自己的 delta 上传 `true`。FrameDelta 不携带任何来源标记——用户通过外部 Envelope（SourceHostId 等）判断哪个是自己的。

## 用户指南：组件 Entity 字段自动解析

从 `Component<T>` 组件字段可以直接存放 `Entity` 值，指向同帧 deferred 创建的实体。

```csharp
public record struct AIFollow(Entity Target);  // 普通组件，含 Entity 字段

var stream = new CommandStream(world, deferredEntities: true);

var target = stream.Create();   // Entity(-1, 0) — placeholder
var drone = stream.Create();    // Entity(-1, 1)
stream.Add(drone, new AIFollow { Target = target });

stream.Submit();  // 或 Snapshot() + Replay()
// drone.AIFollow.Target 自动解析为真实的 target Entity ID ✅
```

### 哪些场景会自动解析

| 场景 | Submit | Replay |
|---|---|---|
| 新建实体引用另一个新建实体 | ✅ | ✅ |
| 已有实体引用新建实体 | ✅ | ✅ |
| 自引用（A → A） | ✅ | ✅ |
| Clone 出来的实体引用其他实体 | ✅（源组件的 ID 是实时的） | ✅ |
| 被引用实体已取消 Destroy | ❌ 抛 `InvalidOperationException`（"cancelled or unknown placeholder"，分配器修改前拒绝） | ❌ 同 Submit/`Validate` 契约 |

### 约束

- 组件类型必须使用 `LayoutKind.Sequential`（C# 默认）。`LayoutKind.Auto` 会抛出 `InvalidOperationException`
- 递归扫描：嵌套 struct、record 私有 backing field、generic wrapper、`InlineArray` 元素都会展开（`EntityFieldResolver` 用 `recursionStack` 防环）；`LayoutKind.Auto` 的 Entity-bearing 图仍拒绝
- 跨帧引用不要存 placeholder；用 `CommandStream.Track()` 的 `EntitySlot.Value`（或已解析的真实 `Entity`）存组件。`World.TryResolvePlaceholder` 是 internal

### 实现原理（概要）

`EntityFieldResolver` 运行时反射一次组件类型的 `Entity` 字段偏移量，缓存永久。Submit 在写入前逐字段检查——如果是 placeholder 则查 resolveMap 替换为真实 ID。Replay 先把 payload 写进目标 cell，再在该 cell 内原地解析（2026-11-30 起，不再用 `ArrayPool<byte>` scratch），从不修改 delta buffer；不可解析的 placeholder 因此在写入之后才抛，`FrameDelta.Validate()` 会预先拒绝这类 delta。

详细路径见上文"Producer 端实现"和"Consumer 端实现"节。

## 用户指南：EntitySlot —跨帧追踪 deferred entity

当你在 deferred mode 下 `Create()` 拿到 placeholder 后，除了塞进组件字段（自动解析）外，还可以用 `EntitySlot` 追踪解析结果：

```csharp
var slot = stream.Track(stream.Create());
stream.Add(slot, new Health(100));  // 隐式转换 → slot.Value，placeholder 阶段组件自动解析
stream.Submit();
// slot 现在是 real Entity ✅，跨帧持有也有效
world.Get<Health>(slot);            // 隐式转换，等价于 slot.Value
```

`EntitySlot` 有到 `Entity` 的隐式转换（`implicit operator Entity`），可以直接传给任何接受 `Entity` 的方法。

### 锁步中继模式

```csharp
var slot = stream.Track(stream.Create());
var myDelta = stream.Snapshot();
stream.Clear();
// ... 网络交换 ...
foreach (var delta in allDeltas)
    stream.Replay(delta, resolveSlots: delta == myDelta);
slot.Value  // real Entity ✅
```

`stream.Replay(delta, resolveSlots)` 是公开入口（内部落到 internal `World.ReplayCore`）。对 own delta 传 `resolveSlots: true`，对 peer delta 用默认 `false`。用户通过外部 Envelope（`SourceHostId`）判断哪个是自己的。

### 约束

- EntitySlot 不能当组件用（含引用类型，不是 unmanaged）。组件里用 `Entity`（`slot.Value` 或隐式转换）。
- 非延迟模式下 Track 零分配（Entity 内联存储）。
- 延迟模式下每个 Track 分配一个小的 `Slot` 对象（opt-in）。
- `EntitySlot → Entity` 隐式转换始终返回当前最佳值（placeholder 或 real），安全无副作用。

## 坑点

- **placeholder 失效契约**：Snapshot/Submit 后外部 placeholder 引用变成 stale。合法使用下不会触发（placeholder 仅在 record → Snapshot/Submit 之间有效）。
- **cancelled deferred vs cancelled immediate**：cancelled deferred emit 什么都不 emit（不占 id）；cancelled immediate emit Reserve+Release（占 id 槽位保持 host/replica 同步）。
- **跨帧引用用真实 ID**：placeholder 不跨帧，但 `Track()` 得到的 `EntitySlot.Value`（解析后的真实 Entity）可以跨帧直接存组件用。见决策 #3。
- **`_replayPlaceholderMap` 跨帧清零**：`mapLen` 在 `ReplayCore` 入口重置为 0。如果不清零，上一帧的 stale mapping 会被 malformed delta 静默误用。`RestoreState` 同理只清 `_replayMapCount`（使 `TryResolvePlaceholder` 失效），保留数组本身；2026-11-30 前它丢弃数组，导致回滚后的首个 placeholder Replay 每次分配。
- **取消后不得继续把 pending 句柄作为命令目标**：immediate 与 deferred 都适用。非法序列在校验/消费边界被拒绝是允许的，不承诺各入口以相同方式容错，也不为它增加热路径跟踪。`Create → Destroy → Destroy → Snapshot().Validate()` 的 released-entity 异常已按此契约排除为非 bug，见 `kb-code-review-findings.md`。
- **deferred 的当前容忍不是通用 no-op 保证**：`CommandStream.Destroy` 的 `else if (!entity.IsPlaceholder)` 阻止未知/已取消 placeholder 入队；`KnownLimitationTests.Deferred_destroy_twice_on_same_placeholder_cancels_cleanly` 保留这个历史 guard 的见证，不据此要求 immediate 非法输入也被接受。旧层级/并行录制解析路径已退役。
