---
title: 内存安全硬化 — 抗 OOM / 栈溢出 / 算术溢出
module: MiniArch.Core
description: ECS 运行时在对抗性输入下的内存安全防护——int 溢出防线、栈安全、恶意输入拦截、API 验证。每一层有测试证明。
updated: 2026-11-30
---

# 内存安全硬化

> **一句话**：所有来自外部输入（wire、snapshot 文件、恶意 delta）的内存炸裂路径，都封死了。主动调用 `EnsureCapacity(2e9)` 是你的决定，不是攻击。
>
> **2026-11-30 变更**：Replay 的 PreScan 层（`PreScanForCapacity` + entity id clamp + `_replayCreateCounts`）已删除。Replay 不再按 wire id 预分配：只有 `EnsureReplayReservation` 接受的"匹配 free slot / 紧邻 fresh slot"才会增长 entity 存储，而且走与 Submit 相同的倍增路径。decode 路径 6 处 `< 0` 长度守卫也已删除，`ReadVarint` 的 `[0, int.MaxValue]` 范围是唯一负值守卫。

## 这个模块是干什么的

- **不是**新功能——是一套防御层，嵌入 ECS 运行时的各个 entry point
- 负责拦截 4 类致命错误：
  - **int 算术溢出**（segment 容量、buffer 大小、序列化计数）→ 不静默绕回
  - **栈溢出**（`stackalloc` 过大）→ 自动降级到 `ArrayPool`
  - **OOM（预分配）**（恶意 entity ID、恶意 snapshot 元数据）→ clamp + cap
  - **空引用 / 越界**（null 参数、负数 index）→ 及早拒绝
- 这 4 类在游戏 ECS 里直接导致"帧 drop"或"进程挂"；在**内存数据库**场景下意味着"数据静默损坏"或"服务不可用"
- 这个模块不负责：确定性/正确性证明（`kb-safety-proof.md`）、性能优化（`kb-cache-optimization.md`）、功能设计（`kb-design-rationale.md`）

## 架构

```
外部输入
  ├── FrameDelta wire ────────────→ ReadVarint 负数/溢出拒绝（唯一负长度守卫）
  │                                  Validate() 状态机检查
  │                                  EnsureReplayReservation：只接受匹配 free slot / 紧邻 fresh slot
  ├── WorldSnapshot 文件 ──────────→ entitySlotCount ≤ 256M
  │                                  schemaCount ≤ 65536
  │                                  archetypeCount ≤ 262144
  │                                  v5 关系计数必须为 0（旧非零文件拒绝）
  │                                  CRC32 校验（v4 格式）
  ├── CommandStream 录制 ──────────→ ReserveBatchBufSpace 溢出检测
  │                                  追加缓冲统一走 ArrayGrowth（倍增，上限 Array.MaxLength）
  │                                  ArrayPool 降级（stackalloc > 256B）
  └── Public API ──────────────────→ ArgumentNullException.ThrowIfNull
                                      Debug.Assert（预热路径仅在 DEBUG 生效）
```

```
存储层内部
  ├── ComputeSegmentEntityCapacity ─→ perEntity=0 除零守卫
  │                                    Array.MaxLength / perEntity 限制（2^30 钳位是死代码，已删）
  ├── Archetype ctor / EnsureCapacity ─→ flat 容量夹到一段；超过一段即零拷贝晋升（无单块超大数组）
  ├── ComputeColumnLayout ──────────── checked { } 块包装（flat、段、packed backup 共用）
  ├── CopyRows（扩容 / Clone / packed backup 的唯一块拷贝）── checked((uint)(rows * size))
  └── EnsureEntityCapacity / EnsureFreeIdCapacity ── ArrayGrowth.EnsureLength（2·cap 用 long 计算后夹到 Array.MaxLength）
```

### 分层

| 层 | 防护 | 触发条件 |
|----|------|----------|
| **L1: Wire 解码** | `ReadVarint` 负数/5 字节截断检测 | 每个 varint 读取 |
| **L2: Delta 验证** | `Validate()` 状态机检查（Reserve 必须终结、Create 前不可操作、entity shape、全 op type/schema 与组件大小匹配） | `delta.Validate()` 调用 |
| **L3: Replay reservation** | `EnsureReplayReservation` 只接受匹配 free slot 或 `Id == slotCount && Version == 1` 的紧邻 fresh slot；entity 存储按倍增增长。旧 PreScan 层（id clamp + 预计数）2026-11-30 删除 | `Replay` 遇到 Reserve op |
| **L4: 存储分配** | `ComputeSegmentEntityCapacity` 安全容量、`checked` 算术 | 新 archetype / segment |
| **L5: Snapshot Load** | 元数据 cap + CRC | `WorldSnapshot.Load` |
| **L6: API 入口** | `ArgumentNullException.ThrowIfNull` | 所有 public 变参方法 |

## 攻击面验证矩阵

下表保留旧版 `HardeningEdgeCaseTests.cs` 的 20 个测试记录；层级专属项已退役，不可当作扁平版本的当前覆盖证明。

### 算术溢出

| 场景 | 旧行为 | 新行为 | 测试 |
|------|--------|--------|------|
| `perEntity=0` | 除零崩溃 | 返回 65536 段容量 | —（`ComputeSegmentEntityCapacity` 隐式验证） |
| `segCapacity=16, perEntity>134MB` | `16*perEntity` 溢出 | segCap → 1，总大小 ≤ `Array.MaxLength` | —（计算路径变更，构造不可行） |
| `entityCount * elemSize` | 溢出绕回 → 小 buffer | `checked((uint)(...))` → `OverflowException` | —（构造需 268M+ entity 不可行） |
| `_batchBufLen + size` | 溢出绕回 → 小 buffer | 显式 `if` 守卫 + cap | —（`ReserveBatchBufSpace` 隐式验证） |
| `ReadVarint` LEB128 > int.MaxValue | `result` 负数 → 后续 `IndexOutOfRange` | "exceeds int.MaxValue" 提前抛出 | ✅ `Deserialize_rejects_entity_id_exceeding_int_maxvalue` |
| `ReadVarint` LEB128 = int.MaxValue | 正常通过（边界值有效） | 正常通过 | ✅ `Deserialize_accepts_entity_id_at_int_maxvalue_boundary` |
| Set op 组件 size > int.MaxValue | 溢出绕回 | 提前抛出 | ✅ `Deserialize_rejects_component_size_exceeding_int_maxvalue` |

### 栈溢出

| 场景 | 旧行为 | 新行为 | 测试 |
|------|--------|--------|------|
| `scratchSize > 256B`（历史） | `stackalloc scratchSize` → StackOverflow | 当时降级为 `ArrayPool<byte>`；2026-11-30 起 Replay 直接在目标 cell 写入并解析 Entity 字段，已无此 scratch | — |
| `componentCount > 64` | `stackalloc ComponentType[cnt]` → StackOverflow | `ArrayPool<ComponentType>.Shared.Rent(cnt)` | （同） |

### OOM（预分配）

| 场景 | 旧行为 | 新行为 | 测试 |
|------|--------|--------|------|
| 非紧邻 `Reserve(Entity(65536, 1))` + Create | 旧 PreScan 预分配 `_records` | 既非匹配 free slot 也非紧邻 fresh slot → allocator mutation 前抛 "out of sync"；不按 wire id 预分配 | ✅ `Replay_reserve_and_create_with_non_adjacent_fresh_id_fails_clean` |
| `Create(Entity(100M, 1))` | 旧 PreScan 预分配，主 pass `_records[100M]` 越界 | Validate "无 Reserve" 拒绝；Replay 也只在 Reserve 被接受后才增长存储 | ✅ `Validate_rejects_create_with_huge_entity_id_without_reserve` |
| `Destroy(Entity(100M, 1))` | 旧 PreScan 预分配 100M | Replay 的 Destroy = `DestroyIfAlive`，不存在的 id 是 no-op，不增长存储 | ✅ `Replay_destroy_with_huge_entity_id_is_a_noop` |
| 历史：`AddChild parent=Entity(100M, 1)` | PreScan 预分配 | 当时 clamp 覆盖此路径；层级 op 与 PreScan 现均已移除 | —（退役路径） |
| 真实 id 逐帧增长的 Replay（非攻击，分配退化） | 旧 PreScan 每帧把 `_records` 精确扩到 maxId+1，增长中的镜像每帧 LOH 重分配 | 删除 PreScan 后走倍增 `EnsureEntityCapacity` | ✅ `BUG_real_id_replay_grows_entity_records_geometrically` |
| Snapshot `entitySlotCount = 300M` | `new int[300M]` ≈ 1.2GB OOM | 上限 256M，`InvalidDataException` | ✅ `SnapshotLoad_rejects_entity_slot_count_over_256M` |
| Snapshot `schemaCount = 100K` | `new Type[100K]` 分配前无检查 | 上限 65536 | ✅ `SnapshotLoad_rejects_excessive_schema_count` |
| Snapshot `archetypeCount = 300K` | 30 万次循环分配 | 上限 262144 | ✅ `SnapshotLoad_rejects_excessive_archetype_count` |
| Snapshot 非零关系计数 | 旧层级数据若被跳过会静默丢失 | v5 保留计数字段但只接受 0；非零在构造 World 前拒绝 | 历史 `SnapshotLoad_rejects_excessive_hierarchy_link_count` 仅证明旧上限，不能替代新的非零拒绝回归 |
| Snapshot 负元数据 | — | `< 0` 一律拒绝 | ✅ `SnapshotLoad_rejects_negative_metadata_counts` |
| CommandStream buffer 倍增 | 无上限 → `OutOfMemoryException` | 当时 `GrowPendingBatchFor` 上限 `0x40000000`；2026-11-30 起所有追加缓冲经 `ArrayGrowth.NextLength`：`2·current` 用 long 计算再夹到 `Array.MaxLength`，不会溢出为负或无限循环（`ArrayGrowthTests`） | —（构造需~4GB 中间状态不可行） |

### API 空参数

| 入口 | 旧行为 | 新行为 | 测试 |
|------|--------|--------|------|
| `CommandStream.Replay(null)` | `NullReferenceException` | `ArgumentNullException.ThrowIfNull` | ✅ `Replay_null_delta_throws_ArgumentNullException` |
| `CommandStream.SubmitAndSnapshotIntoAsync(null)`（API 2026-11-30 删除；回归改测 `SnapshotInto(null)`） | `NullReferenceException` | 同上 | ✅ `SnapshotInto_null_target_throws_ArgumentNullException`（原 async 版改名） |
| `WorldSnapshot.Load(null)` | `NullReferenceException` | 同上 | ✅ `SnapshotLoad_null_stream_throws_ArgumentNullException` |

### 截断/Malformed 输入

| 场景 | 保护 | 测试 |
|------|------|------|
| Snapshot 文件 < 8 字节 | "Snapshot data is too short" | ✅ `SnapshotLoad_rejects_truncated_input` |
| 空 stream | 同上 | ✅ `SnapshotLoad_rejects_empty_stream` |
| FrameDelta 截断 wire | `InvalidOperationException` + 实例重置 | ✅ `Deserialize_truncated_wire_never_crashes_and_cleans_state`（已有） |
| FrameDelta 随机 garbage | `ArgumentException` 或 `InvalidOperationException` | ✅ `Deserialize_random_garbage_never_crashes`（已有） |
| Reserve 无 Create/Release 终结 | `Validate()` 拒绝泄漏 reservation 的不完整状态机 | ✅ `BUG_Validate_rejects_unterminated_reservation` |
| placeholder 在 Create 前被操作 | `Validate()` 拒绝 replay 中途失败并留下 reservation | ✅ `BUG_Validate_rejects_placeholder_use_before_create` |
| real entity version 为 0 | `ValidateEntityShape()` 拒绝非运行时 handle | ✅ `BUG_Validate_rejects_zero_version_real_entity` |
| Remove 引用未注册 component id | 与 Create/Add/Set 一致地验证 registry | ✅ `BUG_Validate_rejects_unknown_remove_component_type` |
| component 内嵌未 Reserve 的 placeholder | payload dry validation 扫描 Entity 字段并拒绝缺失映射 | ✅ `BUG_Validate_rejects_unreserved_embedded_placeholder` |

## 认知模型

- **把 MiniArch 看作一种内存数据库**：Entity 是行 ID，Component 是列，Archetype 是行簇，Replay 是 WAL replay，Snapshot 是 checkpoint。这样理解之后，checkpoint 加载时不能因为一个恶意头字段就 OOM、WAL replay 时不能因为一个恶意 varint 就栈溢出——这些在游戏 ECS 里是"开发期 bug"，在数据库里是"CVE"。
- 硬化不是"提高内存使用效率"（那是 cache optimization 的工作），而是**保证内存使用上限可预测**，任何外部输入都不能突破这个上限。
- 测试了 20 个 attack surface 场景，覆盖所有已知的恶意输入路径。测试本身充当**可执行的规格文档**：每个 `[Fact]` 方法名指明攻击面 + 预期行为。

## 硬化原则

1. **零热路径退化**——所有兜底走 `checked`（已有 JIT 硬件指令）或 `if (unlikely)`，不改变正常路径的指令流水线
2. **DEBUG 优先，RELEASE 不妥协**——`Debug.Assert` 仅用于不可能状态；所有拒绝输入/防止 OOM 的保护都是无条件（not `#if DEBUG`）
3. **数据优先**——不从数据结构推导安全属性，所有保护路径有测试证明
4. **尽早拒绝**——省去后续所有分配和计算。`ReadVarint` 拦截负数比等下游 `Validate()` 更早；snapshot 元数据 cap 在 `new int[slotCnt]` 之前

## 决策

- **clamp 值选择原则**：下限是"任何合理游戏都不会超过"，上限是"即使超过也不会 OOM"。具体：
  - entitySlotCount：256M 上限 = 1GB slot 表，覆盖所有现实场景
  - schemaCount：65536 上限 = 远多于任何游戏的组件类型数
  - archetypeCount：262144 上限 = 60 个组件类型的全组合数，实际 ≤ 几千
  - v5 关系计数：固定为 0；旧非零文件明确拒绝，不能仅按旧 `entitySlotCount` 上限接受
- **（历史）`Math.Max(_records.Length * 2, 65536)` clamp**：属于已删除的 PreScan 层。2026-11-30 起 Replay 不预扫描：一个 Reserve 只有在命中匹配 free slot 或紧邻 fresh slot（`Id == slotCount`）时才增长存储，单次增长最多一个 slot 并按倍增摊销，所以恶意大 id 不再需要 clamp。
- **为什么不用 `decimal` / `BigInteger`**：性能不可接受。`checked` 是零开销硬件指令；`uint` 转 `int` 配合 `Math.Min` 在 JIT 后是一条 CMOV。

## 入口

- 阅读 hardening 的起点：`tests/MiniArch.Tests/Core/HardeningEdgeCaseTests.cs`（20 个测试，每个对应一个硬化点）
- 实现集中点：`src/MiniArch/Core/Archetype.cs`（`ComputeSegmentEntityCapacity`、ctor 夹取）、`src/MiniArch/Core/FrameDelta.cs`（`ReadVarint`）、`src/MiniArch/Core/WorldSnapshot.cs`（3 个元数据 cap）、`src/MiniArch/Core/World.EntityLifecycle.cs`（`EnsureReplayReservation`）
- 路线图大盘：`.knowledge/kb-hardening-roadmap.md`

## 坑点

- 硬化不消除性能开销——segment 容量=1 时每 entity 分配一个独立数组，回滚备份也是数组级拷贝。这是安全价格，不是 bug
- `snapshot schemaCount` cap 可能阻断极端（> 65536 组件类型）的用户，但这是合理的——如果你有 65536+ 组件类型，你的设计可能有问题
- `ReadVarint` 在 `Deserialize` 阶段就已经抛异常，不是 `Validate` 阶段。这意味着某些"按设计应该走到 Validate 才拒"的 wire 在解码阶段就被拒绝了，5 个现有测试因此更新了期望值。它返回 `[0, int.MaxValue]`，所以下游 decode 不再单独检查负长度（`ReadBytes(-1)` 仍由无符号截断检查拒绝）
- DEBUG-only 保护（如 `AssertNoStructChange`）不会在 RELEASE 构建中触发。依赖这些保护的代码必须额外提供无条件 fallback 或者确保逻辑上不可能触发；旧层级 restore 的 `ValidateAddChild` 已随层级能力退役
- Replay 写 `_records[entity.Id]` 之前必须先经过 `EnsureReplayReservation`（它负责增长存储并拒绝不兼容的 id）；Destroy 走 `DestroyIfAlive` 的范围检查。不要再加"按 wire 预扫描并预分配"的路径——那正是被删除的 PreScan 的 OOM 面与每帧重分配来源
