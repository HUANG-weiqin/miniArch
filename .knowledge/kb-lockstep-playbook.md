---
title: Lockstep Playbook
module: Meta
description: End-to-end guide for implementing lockstep multiplayer on miniArch — from recording commands to peer synchronization and divergence detection
updated: 2026-11-30
---
# Lockstep Playbook

## 这个模块是干什么的

- 这个页负责：
  - 结论：这是帧同步的**导航 spine 页**——把分散在多个 kb 页中的信息串成一条线。每一步只给结论 + API 调用顺序，深度细节在各子页。
  - 给出多 host lockstep 的端到端调用顺序：初始化 → 录制 → Snapshot → 发送 → Replay → 游戏逻辑 → checksum。
- 这个页不负责：
  - 传输、丢包重排、late-join、resync 等网络问题：库不提供，见"决策"下的"尚未解决的网络问题"。
  - 各 API 的完整契约：见"入口"的相关页面表。

## 架构

端到端流程分两段：所有 host 初始化一次，之后每个 host 每帧独立 tick。

### 1. 初始化（所有 host）

```csharp
var world = new World();
// 多 host lockstep 模式：id 模式在构造时固定，之后不可切换
var stream = new CommandStream(world, deferredEntities: true);  // Create() 返回 placeholder Entity(-1, seq)
```

> 详见 `kb-deferred-create-design.md`

### 2. 每帧 tick（每个 host 独立执行）

```
┌─ Host A ──────────────────────────────────────────────┐
│ 2a. 录制命令                                            │
│   stream.Create(...); stream.Set(...); stream.Destroy(e);│
│                                                        │
│ 2b. 生成 delta                                         │
│   var delta = stream.Snapshot();  // placeholder delta │
│   stream.Clear();                 // 中继模式不清 world │
│                                                        │
│ 2c. 发送                                               │
│   socket.Send(delta.AsSpan());    // buffer 就是 wire  │
└────────────────────────────────────────────────────────┘

         ┌─ 网络 ─┐
         ▼        ▼

┌─ Host B ──────────────────────────────────────────────┐
│ 2d. 接收 N 个 host 的 delta                            │
│   deltaA.Deserialize(socketA.Recv()); // 复用实例      │
│   deltaB.Deserialize(socketB.Recv()); // 拷贝后扫结构  │
│   // 不可信 wire：Replay 前先调 deltaX.Validate()      │
│                                                        │
│ 2e. 按固定 host 顺序 replay                            │
│   stream.Replay(deltaA);  // placeholder→local id 映射 │
│   stream.Replay(deltaB);  // World.Replay 已不是公开 API│
│                                                        │
│ 2f. 执行游戏逻辑（query + system）                      │
│   foreach (var chunk in world.Query(desc).GetChunks())│
│       ...                                              │
│                                                        │
│ 2g. 帧末 checksum 校验（可选，每隔 N 帧）                │
│   var hash = world.Checksum();  // 32 bytes SHA-256    │
│   // 广播 hash，与所有 peer 比较                         │
└────────────────────────────────────────────────────────┘
```

> **关键**：所有 host 必须从 frame 0 完整重放。不支持断点续传/增量同步（见 `kb-deferred-create-design.md` "约束"段与 `kb-command-stream.md` 的 consume 契约）。
>
> **Replay 后查询自己创建的 placeholder 对应的本地 real entity**：
> ```csharp
> var myPlaceholder = myStream.Create();
> var slot = myStream.Track(myPlaceholder);   // Snapshot + Clear 前注册
> var myDelta = myStream.Snapshot();
> myStream.Clear();
> myStream.Replay(myDelta, resolveSlots: true);
> var real = slot.Value;                      // 当前 World 中解析后的 Entity
> world.Set(tracker, new Target { Value = real });
> ```
> peer delta 不属于此 slot，不传 `resolveSlots: true`；详见 `kb-deferred-create-design.md` EntitySlot 节。

## 决策

- 库只提供录制、序列化、重放与 checksum，传输层与网络恢复由调用方实现（下表）。
- id 模式在 `CommandStream` 构造时固定（`deferredEntities: true` 才返回 placeholder），之后不可切换。
- 所有 host 必须从 frame 0 完整重放，不支持断点续传或增量同步。

### 尚未解决的网络问题（OUT OF SCOPE）

| 问题 | 状态 | 备注 |
|------|------|------|
| 传输层（UDP/TCP/WebSocket） | ❌ | `socket.Send` 是伪代码，transport 由调用方实现 |
| 丢包/乱序重排 | ❌ | 调用方需按帧号排序后逐个 Replay |
| Late-join / 断线重连 | ❌ | 无 checkpoint / id remap 机制 |
| Divergent peer resync | ❌ | `EnsureReplayReservation` 抛异常而非尝试对齐 |
| Client prediction + rollback | ⚠️ 有基础 | `CaptureState/RestoreState` 支持 GGPO 式原地回滚，但无 netcode 层集成；Capture 拒绝 outstanding real-id reservation，Restore 后旧 CommandStream 帧须 `Clear()` 丢弃（`docs/api.md` Rollback contract） |

## 认知模型

- 把 lockstep 看成"同一 delta 序列 + 同一初始状态 → 同一 World"：每个 host 按固定 host 顺序 Replay 全部 delta，checksum 只用来发现偏离，不负责修复。

### 决定性行为

| 性质 | 状态 | 验证测试 |
|------|------|---------|
| 同一 delta 序列重放到 N 个 world → 状态一致 | ✅ | `FrameDeltaDeterminismTests` |
| Submit(源) == Replay(副本) | ✅（含同帧 Remove+Add 同组件） | `SubmitReplayParityTests`（如 `Remove_then_Add_same_component_same_frame`） |
| 跨帧 id 回收正确 | ✅ | `CB_destroy_then_recycle_round_trip_preserves_id_allocation` |
| Placeholder→local id 映射 | ✅ | `kb-deferred-create-design.md` ReplayCore 段 |

## 入口

### Divergence 检测

| 场景 | API | 详见 |
|------|-----|------|
| 同 delta 序列的 peer 间校验（标准 lockstep rollback 投影） | `world.Checksum()` | `kb-snapshot-persistence.md` Checksum 段 |
| 应具有精确 v5 persistence state 的 world 间校验 | `world.CanonicalChecksum()` | 同上；包含 initial archetype capacity（原称 chunk capacity）、全部 slots 与 free-list 顺序，不包含空原型 |
| 只要求业务 entity 等价，允许持久化细节不同 | `WorldDiff.Compare()` + 所需 domain digest | `kb-ecs-diagnostics.md` |

### 相关页面

| 步骤 | 深度文档 |
|------|---------|
| 步骤 1 初始化 | `kb-deferred-create-design.md`（`deferredEntities` 构造参数全貌） |
| 步骤 2a-2b 录制+生成 delta | `kb-command-stream.md`（CommandStream API + "FrameDelta 结构与预算边界"） |
| 步骤 2c-2d 序列化 | `kb-command-stream.md`（AsSpan / Deserialize；`FromWire` 已于 2026-11-30 删除） |
| 步骤 2e replay | `kb-deferred-create-design.md`（Consumer 端 `ReplayCore` / `EnsureReplayReservation`） |
| 步骤 2g checksum | `kb-snapshot-persistence.md`（Checksum 双模式段） |
| Rollback 基础 | `kb-snapshot-persistence.md`（CaptureState/RestoreState + 命令时间线合同） |

## 坑点

- 不可信 wire 必须先 `Validate()` 再 `Replay`；`Replay` 中途遇到目标 World 契约错误时已执行的操作不会回滚（见 `kb-code-review-findings.md`"当前未修风险"）。
- `resolveSlots: true` 只用于本 stream 自己的 delta；peer delta 不属于这些 slot。
- `RestoreState` 后，旧 `CommandStream` 帧必须 `Clear()` 丢弃；`CaptureState` 拒绝还有 real-id reservation 的 World。
- 选错校验 API 会误报或漏报：peer 间用 `Checksum()`，需要精确持久化状态一致才用 `CanonicalChecksum()`（见上方"Divergence 检测"）。
