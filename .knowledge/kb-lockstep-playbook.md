---
title: Lockstep Playbook
module: Meta
description: End-to-end guide for implementing lockstep multiplayer on miniArch — from recording commands to peer synchronization and divergence detection
updated: 2026-12-13
---
# Lockstep Playbook

## 这个模块是干什么的

- 这个页负责：
  - 结论：这是帧同步的**导航 spine 页**——把分散在多个 kb 页中的信息串成一条线。每一步只给结论 + API 调用顺序，深度细节在各子页。
  - 给出多 host lockstep 的端到端调用顺序：初始化 → 录制 → Snapshot → 发送 → Replay → 游戏逻辑 → checksum。
- 这个页不负责：
  - 传输、丢包重排、成员管理等网络问题：库不提供，见"决策"下的"尚未解决的网络问题"。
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

> **关键**：从共同初态或保留行序的检查点起，逐帧完整重放；不可跳帧。`FrameDelta` 不是全量状态。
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

- 库提供录制、序列化、重放、检查点与 checksum，传输层与网络恢复由调用方实现（下表）。
- id 模式在 `CommandStream` 构造时固定（`deferredEntities: true` 才返回 placeholder），之后不可切换。
- 检查点只替代此前的历史；不含后续帧或应用状态。

### 尚未解决的网络问题（OUT OF SCOPE）

| 问题 | 状态 | 备注 |
|------|------|------|
| 传输层（UDP/TCP/WebSocket） | ❌ | `socket.Send` 是伪代码，transport 由调用方实现 |
| 丢包/乱序重排 | ❌ | 调用方需按帧号排序后逐个 Replay |
| Late-join / 断线重连 | ⚠️ 有基础 | 支持检查点 + 追帧恢复副本；连接、成员变更、传输和切换协议由应用负责 |
| Divergent peer resync | ❌ | `EnsureReplayReservation` 抛异常而非尝试对齐 |
| Client prediction + rollback | ⚠️ 有基础 | `CaptureState/RestoreState` 支持 GGPO 式原地回滚，但无 netcode 层集成；Capture 拒绝 outstanding real-id reservation，Restore 后旧 CommandStream 帧须 `Clear()` 丢弃（`docs/api.md` Rollback contract） |

### 单端读档与继续模拟（2026-12-12）

**v5 存档相等不保证单端 Load 后能与未读档端继续锁步。** `CanonicalLayout.OrderById` 按原型内实体 ID 排序，默认 Query 则保留物理行序。只比较读档时的 `CanonicalChecksum()`，看不到这个差异。不要为此改变 v5 字节或现有 Query 顺序合同。

- 最小验证（`a81e3bb`，仓库外 Release 探针）：同一原型依次创建 ID 0–3，销毁 0；A 原样保留，B 从 A 的 v5 存档 Load。A/B 行序 `3,1,2` / `1,2,3`，`CanonicalChecksum()` 相同，`Checksum()` 不同。两端执行同一 `Destroy(in query)` 清空原型，按各自行序回收 ID，这时 `Checksum()` **相同**（不看 free-list），`CanonicalChecksum()` **不同**。再 Replay 同一个经 Validate 的单条 deferred Create（含组件），分别得到 ID 2 / 3。另一个从同一存档 Load 的对照端与 B 三步 canonical 均一致。
- 正例（同一探针环境，独立调用 `BulletLockstep.Demo`）：2 hosts、players + boss，分别在已跑 50/150/300 帧后只用 `ReplaceHostWorld` 重载 0 号端，再 `Tick` 300 帧。每帧 canonical 仍一致，但窗口开始、结束时 `Checksum()` 均不同。两端共同重载或只替换为 Clone 的对照组两种校验在窗口两端都一致。样例的 `BulletLifetimeSystem` 在销毁前显式排序；不能据此推导任意系统都可续跑。
**单端恢复流程**（`docs/api.md` → Catching up a replica）：

1. 权威端完成帧 N 的所有命令和系统后 `SaveCheckpoint`，保留 N+1 起的有序历史。普通 v5 只适合所有端从相同存档重新出发。
2. 新端先按相同顺序注册组件（delta 使用运行时 type id），再从限长流 `LoadCheckpoint` 到独立候选。重建 query/stream，补齐帧号、RNG、输入与成员等外部状态。
3. 按帧 Deserialize + Validate，按 host 顺序 Replay 并运行同一套系统。与权威端同帧比对 **两种** checksum，成功才接管；失败丢弃候选（Replay 无事务性），用 `WorldDigest` 的 `PerArchetype` 与 `FreeList` 定位。
4. 回归：`LockstepCheckpointTests` 四实体复现与后续 ID 复用、真实 ID replay；`kb-bullet-lockstep-demo.md` Slice 10 验证追帧、接管和持续收敛。单端性能测量入口见 `kb-perf-harnesses.md` 的 `LockstepFrame.Perf`。

### 每帧完整校验的单端 A/B（2026-12-13）

**4 host、50 万实体的本地帧 p50 35.52 → 9.81 ms**，每帧仍执行一次 `Checksum()`，没有把校验移出计时段或摊到其他帧。`22328ec` 对按列校验版，同一 Release `LockstepFrame.Perf.dll` 只换运行时，5700X3D、掩码 `0x5500`，4 对 AB/BA 独立进程。默认 1 万 → 10 万 → 50 万；各预热 40 帧、测 200 帧，按进程结果取中位数（不是把所有帧混算分位）。[原始 CSV](../docs/reports/2026-12-13-checksum-frames.csv)；算法及单项对照见 `kb-snapshot-persistence.md`。

| 实体 | 总帧 p50 ms（旧 → 新） | 总帧 p99 ms | Verify 均值 ms | Verify 占比 | 分配 B/帧 |
|---|---:|---:|---:|---:|---:|
| 1 万 | 1.327 → 0.311 | 1.970 → 0.339 | 0.989 → 0.172 | 89.3% → 55.0% | 993 → 345 |
| 10 万 | 6.681 → 1.938 | 6.973 → 2.885 | 6.266 → 1.519 | 93.4% → 75.6% | 1502 → 854 |
| 50 万 | 35.516 → 9.813 | 36.084 → 10.186 | 33.112 → 7.453 | 93.1% → 75.7% | 1458 → 810 |

- 三种规模的总帧 p50 与 p99 均 4/4 对下降。每次进程、每个规模的 8/16 帧回滚均收敛（每深度 7 次，计时外比双 checksum）。Verify 自身分配 993 → 345 B/帧；10 万与 50 万的帧内仍约四分之三时间用于校验。
- 这是单端模拟，不含真实网络收发、等待、远端生成与目标规划，不能直接换算端到端游戏帧率。1 万是首场，分层编译期间旧版均值低于 p50；别把这个分位数比值当纯校验吞吐。完整计时范围与下方旧版定位一致。

### 本地一端的完整帧开销（2026-12-12）

`dotnet run -c Release --project tools/perf/LockstepFrame.Perf`。本机默认 4 host，预热 40 帧、量 200 帧，每帧 `Checksum()`；回滚各 7 次。时间为 ms，百分比按均值而非分位数算，数字是单轮定位证据，不作吞吐门槛。

| 实体 | 总帧 p50 / p99 | Verify 占比 | Replay 占比 | 发 / 收 B 每帧 | 分配 B 每帧 | 回滚 8 / 16 帧总 p50 |
|---|---:|---:|---:|---:|---:|---:|
| 1 万 | 1.34 / 1.87 | 89.6% | 3.6% | 859 / 2577 | 993 | 0.39 / 0.76 |
| 10 万 | 6.87 / 9.37 | 92.8% | 0.7% | 9135 / 27443 | 1502 | 2.39 / 5.60 |
| 50 万 | 36.69 / 43.18 | 92.8% | 0.8% | 46360 / 139096 | 1458 | 18.38 / 36.92 |

- 本地 Record → SnapshotInto → Clear → Wire（复用缓冲拷贝）→ 远端 Deserialize / Validate → 全部 Replay → System → Verify → Capture（含淘汰）。按 `Id % hosts` 在同一个 World 上模拟远端；排除选目标、远端生成 delta、网络传输和等待。Set 约 2%，创建/销毁/加减 Buff 各约 0.2%。分配按计时段当前线程统计，含 checksum 和部分 delta 扩容。不是 N 个独立世界的总耗时。
- 回滚量 `RestoreState` + 历史 Replay / System / Capture，不重复解码、Validate 和逐帧哈希；试验末尾在计时外比对两种 checksum。2、4、8 host × 3 规模均收敛。`--rollback off` 只关闭回滚试验，仍量 Capture。
- 这组负载的瓶颈是逐帧全量校验，不是 Replay。`--checksum-every 10` 可拆看普通帧，但会延后失步检测，且校验帧尖峰仍在。不同 host 数总实体数固定，工作被重新分摊；不要据一次执行的噪声或不同规模的 JIT 预热情况推断扩展性。
- 10 万实体补测（affinity `0x5500`，预热 120 帧）：2/4/8 host 本地发出约 18.3/9.2/4.6 kB，接收 18.3/27.4/32.0 kB，逐帧 Verify 均占 92%–93%。另跑 4 host 每 10 帧校验一次，p50 0.66 ms、p99 7.45 ms；机器负载波动大，不按绝对耗时计算加速比。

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
