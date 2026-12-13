---
title: 确定性证明 — Lockstep ECS 库级确定性验证
module: DeterminismProof
description: miniArch 确定性保证的 10 维证明矩阵、实证数据与边界；含字段级 canonical checksum（只观察非空原型）和注册顺序边界
updated: 2026-12-13
---

# 确定性证明 — Lockstep ECS 库级确定性验证

> 本文档记录 miniArch 作为 lockstep ECS 库的确定性边界。下列旧版 seed/帧数与层级相关回归是当时证据，不是 2026-10-10 扁平实体迁移后的重新测量；当前迁移边界见 `kb-hierarchy-runtime.md`。

## 这个模块是干什么的

- 这个模块负责：
  - 集中记录 miniArch 的确定性审计结论（10 个维度）
  - 列出每个维度的实证数据（测试命令、seed 数、帧数、结果）
  - 明确确定性的边界（哪些在库范围内、哪些是应用层责任）
  - 记录已发现并修复的确定性漏洞（LayoutKind.Auto）
- 这个模块不负责：
  - 性能基准（见 `kb-hero-pipeline-regression.md`、`kb-ecs-comparison.md`）
  - API 设计决策（见 `kb-design-rationale.md`）
  - 架构审视（见 `kb-architecture-review.md`）

---

## 架构

- 核心组成：10 个维度的审计总表 → 逐维度详解（代码位置、测试、实证数据）→ 与其他 C# ECS 库的对比。
- 正文里第 10 维（Query 迭代顺序）排在第 9 维之前，编号以总表为准。

### 确定性审计总表（2026-07-11）

| # | 维度 | 判定 | 置信度 | 关键证据 |
|---|------|------|--------|----------|
| 1 | Entity ID 分配 | ✅ 强确定 | 高 | LIFO free-list + shift-not-swap + B5/B6 bug fix |
| 2 | 版本号 | ✅ 强确定 | 高 | wrap-to-1 + 500K 帧 rollover 测试 |
| 3 | Submit/Replay 顺序 | ✅ 强确定 | 高 | Create→Ops→Destroy 阶段收敛；B6 历史见下 |
| 4 | Sort/Dedup | ✅ 强确定 | 高 | sort key 唯一（entity id / component type id） |
| 5 | Archetype byte layout | ✅ 强确定 | 高 | LayoutKind.Auto 拦截修复（2026-07-10） |
| 6 | Varint/Hash | ✅ 强确定 | 高 | LEB128 + SHA-256 + CRC32（标准算法） |
| 7 | CanonicalChecksum | ✅ 强确定 | 高 | v5 canonical traversal + 字段级 LE codec + SHA-256 |
| 8 | Soak 实证 | ✅ 证据级 | 极高 | 259 seed × 6.4M 帧 + 多 host lockstep soak |
| 9 | Placeholder E2E | ✅ 强确定 | 高 | 两阶段 emit + 目标 cell 内解析 + EntityFieldResolver |
| 10 | **Query 迭代顺序** | ✅ **强确定** | **高** | **QueryOrderingTests + 跨进程 AB/BA 存档加载顺序回归；同 World 结构历史下不依赖其他 World 注册顺序** |

**结论：10/10 维度在 2026-10 快照时全部通过，无已知遗留漏洞。** 该结论是历史快照，不是逐版本复验：B3 已随层级退役；B1/B4 当时内部 raw/typed Add 的“覆盖写入”后来收紧为公共 strict Add（见 `kb-code-review-findings.md` B1-B6 表）。

---

### 各维度详解

#### 1. Entity ID 分配确定性

**机制**：LIFO free-list stack。`AcquireEntityId` 弹出 `_freeIds[--_freeIdCount]`（空时追加 fresh slot），`KillEntityRecord` 推进 version 并压入 `_freeIds[_freeIdCount++]`。分配器操作只有一个 owner（`World.EntityLifecycle.cs`），且只经 `EnsureFreeIdCapacity` 增长 free-list（调用方在首个存储变更前预留容量）；Load/Clone 经 `SetSnapshotFreeList` 按原顺序整体装入 free list（自行 resize）。2026-11-30 的 owner 收敛（删除 `Push/PopFreeIdUnsafe`、`AcquireEntityIdUnsafe` 改名）不改变 free-list 顺序、分配顺序或 wire 字节。

**保证**：同一 destroy 序列 → 同一 push 顺序 → 同一 pop 顺序。

**守护**：
- B5：`TryTakeFreeId` 栈顶直接弹出，中段标洞，`CompactFreeIds` 按原顺序收紧后缀，等价于逐次左移而非 swap。混合 placeholder 弹栈跳过洞；Replay 异常也压缩。
- B6：`AlignCancelledBatchFreeListOrder` 仅重新压入版本仍匹配且仍空闲的取消项，按创建顺序对齐 wire。

**测试链接**：
- `tests/MiniArch.Tests/Core/RealIdBatchCancelReplayTests.cs` → 大批取消顺序、同帧复用、混合跨洞、失败前缀、恢复后再预留

- `tests/MiniArch.Tests/Core/FrameDeltaDeterminismTests.cs` → `Submit_and_Replay_free_list_diverges_with_reverse_destroy_order`
- `tests/MiniArch.Tests/Core/TrickyEdgeCaseTests.cs` → `Create_many_then_selective_destroy_then_create_single_verifies_free_list_correctness`
- `tests/MiniArch.Tests/Core/TrickyEdgeCaseTests.cs` → `Destroy_and_recreate_cycle_preserves_correct_versions_across_many_iterations`

**代码位置**：
- `src/MiniArch/Core/World.EntityLifecycle.cs`（AcquireEntityId / KillEntityRecord(s) / ReserveEntity / TryReleaseReserved / EnsureFreeIdCapacity）
- `src/MiniArch/Core/World.EntityLifecycle.cs`（TryTakeFreeId / CompactFreeIds / RepushFreeIds）

#### 2. 版本号确定性

**机制**：`Entity(int Id, int Version)`。每次 destroy 后 `Version + 1`，`int.MaxValue` 时 wrap to 1。

**保证**：单调递增 + 确定性 wrap，不依赖平台行为。

**测试链接**：
- Soak test `--sweep` 模式含 `Version Rollover` 边界测试（cap=10 floor=1, 500K 帧, 353K creates）

**代码位置**：
- `src/MiniArch/Core/World.EntityLifecycle.cs`（NextEntityVersion）

#### 3. Submit/Replay 顺序确定性

**机制**：Submit（`ApplyPrepared`）、emit（`EmitPrepared`，Snapshot/SnapshotInto 共用）与 Replay 三个路径显式共享同一操作顺序：`Create → Ops(Set/Add/Remove) → Destroy`。

**保证**：`ApplyPrepared` 与 `EmitPrepared` 实现均显式保持相同阶段顺序。

**守护**：
- `AlignCancelledBatchFreeListOrder` 保证 cancelled batch 的 free-list entries 在 Submit 时对齐 wire 顺序
- `EmitPendingEntities` 的 deferred mode 两阶段写出（Reserve 全部 → Create 全部；直接写 wire，2026-11-30 起无预算 sink）保证 placeholder→real 映射在 Create payload 读取前已建立

**测试链接**：
- `tests/MiniArch.Tests/Core/SubmitReplayParityTests.cs`（8 个 `[Fact]`）
- `tests/MiniArch.Tests/Core/SubmitReplayRestoreParityTests.cs`（8 个三路 parity：P1-P4、P6-P9；**没有 P5**）

**代码位置**：
- `src/MiniArch/Core/CommandStream.Submit.cs`（ApplyPrepared、EmitPrepared、AlignCancelledBatchFreeListOrder）
- `src/MiniArch/Core/CommandStream.Pending.cs`（EmitPendingEntities）

#### 4. Sort/Dedup 确定性

**机制**：`SpanSorting.SortAndDeduplicate` 用 `Span<T>.Sort()`（introspective sort，非稳定排序）。

**保证**：所有 sort key 唯一（entity id / component type id），无 ties → introspective sort 的不稳定性不引入跨 host 分歧。

**代码位置**：
- `src/MiniArch/Core/SpanSorting.cs:5-23`

#### 5. Archetype Byte Layout 确定性

**机制**：`ComputeColumnLayout` 按 `elementSizes` 排列，`AlignUp(totalBytes, Min(elementSize, 8))`。Element size 来自 `Unsafe.SizeOf<T>()`。

**保证**：
- `LayoutKind.Sequential`（C# 默认、record struct 默认）→ 跨 host 一致
- `LayoutKind.Auto` → **被 `ThrowIfManagedComponent` 拒绝**（2026-07-10 修复顶层；2026-11-30 扩到字段图任意深度）

**修复记录**：
- **漏洞**：`ThrowIfManagedComponent` 只检查 managed references，不检查 `LayoutKind.Auto`。含 `LayoutKind.Auto` 且无 Entity fields 的组件被静默接受；CLR 可重排字段，导致 raw component-cell storage/FrameDelta 在不同 host 上被解释为不同逻辑字段。WorldSnapshot v5 的字段 codec 不读取 padding/布局，但共享存储边界仍必须拦截 Auto layout。
- **修复**：在 `ThrowIfManagedComponent` 中增加 `LayoutKind.Auto` 检查，throw `NotSupportedException`。
- **影响**：3 行核心代码，0 回归（902 测试全 PASS）。
- **测试**：`tests/MiniArch.Tests/Core/TrickyEdgeCaseTests.cs` → `Layoutkind_auto_component_rejected_for_determinism` / `Layoutkind_sequential_component_accepted_normally` / `Record_struct_component_accepted_normally`
- **2026-11-30 补漏（S2）**：原检查只看组件自身的 `StructLayoutAttribute`，`struct Outer { AutoInner I; }` 可被存储并以 raw bytes 经 FrameDelta/Clone 传播，直到 Save/Checksum 才抛。现在 `ThrowIfManagedComponent` 调 `ComponentLayout.FindAutoLayout`（按 Type 缓存的递归字段走查；enum 与 primitive 在任何深度豁免；InlineArray 经其元素字段检查），在 Create/Add 时拒绝并点名嵌套类型。**行为变化**：含 `DateTime`、`DateTimeOffset`、`ValueTuple` 或 Auto 元素 InlineArray 字段的组件现在在存储准入时就被拒绝。回归：`BUG_nested_auto_layout_field_is_rejected_at_storage_like_a_top_level_one`、`Enum_and_primitive_fields_are_accepted_at_any_depth`。
- 准入时机未变：拒绝仍发生在原型构造时（Submit/Replay 中途遇到新原型也一样），`FrameDelta.Validate` 与 CommandStream preflight 不检查 Auto；这是既有的 backstop 设计，见 `kb-code-review-findings.md` 非 bug 表。

**代码位置**：
- `src/MiniArch/Core/Archetype.Storage.cs`（ThrowIfManagedComponent，调用 `ComponentLayout.FindAutoLayout`）
- `src/MiniArch/Core/ComponentLayout.cs`（原 `ManagedReferenceCheck.cs`；`IsManaged` / `FindAutoLayout` / 字段偏移，存储准入、持久化 plan 与 schema import 共用）
- `src/MiniArch/Core/Archetype.Storage.cs`（ComputeColumnLayout）

#### 6. Varint/Hash 确定性

**机制**：
- LEB128 varint：`(int)((uint)value >> 7)` — C# 语义定义明确，跨平台一致
- SHA-256：FIPS 180-4 标准，所有 .NET runtime 实现一致
- CRC32：IEEE 802.3 标准（`System.IO.Hashing.Crc32`），跨平台一致

**代码位置**：
- `src/MiniArch/Core/FrameDelta.cs`（WriteVarintAt）
- `src/MiniArch/Core/WorldSnapshot.cs`（SHA-256）
- `src/MiniArch/Core/WorldSnapshot.cs`（CRC32）

#### 7. CanonicalChecksum 确定性

**机制**：
- `CanonicalChecksum = SHA256(P(World))`；`P(World)` 与 `WorldSnapshot.Save` 使用完全相同的 `WriteSnapshot(checkpoint: false)` traversal，仅不包含 Save 的 CRC trailer。
- schema 以精确 `AssemblyQualifiedName` ordinal 排序；archetype 顺序（2026-11-30 起）直接取 `World.Archetypes` 中的非空原型——它由 `World.PublishArchetypeSnapshot` 按排序后的类型身份序列插入，与 schema-index signature 字典序相同，所以删掉了 WorldSnapshot 自己的再排序，字节不变（V5 格式哨兵钉住）。不读取 `ComponentType.Value`。**耦合**：改 World 原型比较器即改 v5 字节与 Checksum，见 `kb-snapshot-persistence.md`。
- 每个 archetype 内 entity id 严格升序，component values 跟随同一 row permutation；关系计数固定为 0；free list 保持 allocator stack 顺序。
- component 不再喂 raw memory。缓存的字段计划按 field name ordinal 展开 nested unmanaged structs、fixed buffers 与 inline arrays，primitive 固定宽度 little-endian，bool 规范化为 0/1，完全忽略 CLR padding/offset/pack。
- schema shape 同时进入 payload，字段增删/改名/改类型和 nested/array shape 变化都会改变或拒绝 checksum。

**保证**：相同组件类型与完整持久化状态，即使 CLR padding 内容或 component 注册顺序不同，也得到相同 v5 bytes 与 canonical checksum。它观察 initial archetype capacity（原称 chunk capacity，字节不变）、slot table、固定为 0 的关系计数和 ordered free list；**不观察 empty archetype**（只收录非空原型及其用到的 schema），因此仍不是忽略存储形状的“业务逻辑等价”hash。

**测试链接**：
- `tests/MiniArch.Tests/Persistence/WorldSnapshotTests.cs`（padding poison、注册顺序、fresh-process、round-trip、schema corruption）
- `tests/MiniArch.Tests/Core/FrameDeltaDeterminismTests.cs`
- `tests/MiniArch.Tests/PropertyBased/ReplayConvergencePropertyTests.cs`

**代码位置**：
- `src/MiniArch/Core/WorldSnapshot.cs`（internal `ComputeCanonicalChecksum` / `WriteSnapshot` / component plan；公开入口是 `World.CanonicalChecksum()`）
- `tests/MiniArch.Tests/Persistence/V5FormatSentinelTests.cs`（固定 Save 字节、`CanonicalChecksum`、`Checksum` 的金标准）

`Checksum()` 是另一个有意保留的 rollback/lockstep 投影：它排除 initial archetype capacity、empty archetypes 和 free list，且保留 component physical-row order。两者都是可用的 rollback parity 工具（canonical 自 2026-09-28 起也不再因空原型而分歧）；区别只在于观察边界，不要把它们当成同一个 hash 互换。单端恢复要保留物理行序和 free-list，使用 `LoadCheckpoint` 而非 v5 `Load`，再做双校验，见 `kb-lockstep-playbook.md`。

#### 8. Soak 实证

**单 host soak**（Submit vs Replay 双路径）：
- 历史批次：259 seed × 6.4M 帧全 PASS（层级删除前）
- 复验示例：`--sweep 32` 表示连续跑 32 个 seed，不是 259 seed；不要把示例命令与历史批次数混写
- 发现并修复：6 个库级 bug（B1-B6）

**多 host lockstep soak**（N host Replay 路径收敛）：
- 命令：`dotnet run -c Release --project tools/lockstep-soak/MiniArch.LockstepSoak`
- 结果：4 host 每帧 CanonicalChecksum 跨 host 比对 PASS
- 拓扑：每 host 独立 World + 独立 id allocator + `deferredEntities: true` 的 CommandStream + relay 模式

**Determinism test**：
- 命令：`dotnet run -c Release --project tools/soak/MiniArch.Soak -- --determinism --frames 200000`
- 结果：同 seed 跑 2 次，字节级一致

**测试链接**：
- `tools/soak/MiniArch.Soak/`（单 host soak）
- `tools/lockstep-soak/MiniArch.LockstepSoak/`（多 host lockstep soak）

#### 10. Query 迭代顺序确定性

**机制**：Query 先按 archetype 身份集合排序，再按各 archetype 的物理行顺序遍历：
- `_archetypeSnapshot` 在新 archetype 发布时排序插入。比较器先把每个签名内的组件类型身份按 ordinal 排序，再比较身份序列；v5 可持久化类型采用精确 `AssemblyQualifiedName`。`Signature` 的运行时组件 ID 仍负责存储和匹配，不充当迭代排序键。
- `QueryCache.RebuildCache` 按 `_world.Archetypes` 的顺序建立匹配 archetype 与 chunk views；稳态枚举不执行类型身份排序。
- 同一 archetype 内 entity 按存储行顺序遍历；新实体 append，删除时 swap-remove。各访问路径（foreach / GetChunks / 内部按 chunk 读的 `GetArchetypeSpan` 读者）保持同序；所有读者都按 chunk 读同一份存储（平坦实体缓存 2026-11-30 删除）。
- `OrderByComponent<T>` 的相等键按 `Entity.Id` 排（2026-11-30），所以有序查询的结果不依赖存储历史，源 World 与 Load 后的 World 一致（`UserQueryTests.BUG_OrderByComponent_ties_*`）。

**保证与边界**：同一 v5 World 状态和本 World 后续结构变更序列下，即使其他 World 的存档先加载并改变共享 registry 的 ID 分配，默认 Query 顺序仍相同；依赖这一顺序的 `Destroy(query)` 也不会因此改变 free-list 演化。不同的本 World 结构变更历史仍可产生不同物理行顺序；不承诺跨版本类型身份兼容，也不改变 FrameDelta 对注册顺序的要求。

**代码位置**：
- `src/MiniArch/Core/World.QueryCache.cs`（PublishArchetypeSnapshot——稳定身份排序插入）
- `src/MiniArch/Core/QueryCache.cs`（RebuildCache——按 World 顺序重建）
- `src/MiniArch/Core/World.EntityLifecycle.cs`（Destroy(query)——消费 Query 顺序）
- `src/MiniArch/Core/Archetype.Storage.cs`（AddEntity/RemoveAt——物理行顺序）

**测试链接**：
- `tests/MiniArch.Tests/Core/QueryOrderingTests.cs`（签名、物理行及访问路径顺序）
- `tests/MiniArch.Tests/Persistence/WorldSnapshotTests.cs`（不同进程的 AB/BA 加载与 Clear→Create 回归）

#### 9. Placeholder E2E 确定性

**机制**：
- Placeholder 创建：`Entity(-1, seq)` — seq = 递增计数器
- Reserve 模式（deferred mode）：先 emit 全部 Reserve，再 emit 全部 Create → 保证 seq→real 映射在 Create payload 读取前已建立
- Replay 路径：placeholder Reserve → `ReserveEntity()` → `map[seq] = real`；real-id Reserve → `EnsureReplayReservation` 只接受 matching free slot 或紧邻 fresh slot（2026-11-30 起不再接受 target 上已预留的 slot，即 producer 不能 Replay 自己的 real-id delta）；不兼容 allocator 在 mutation 前失败
- Entity ref 解析：`EntityFieldResolver.ResolveInPlace` 在 Replay 时自动解析 component 内的 Entity 字段
- 不可变性保证：Replay 不 mutate delta buffer——payload 先写入目标 cell，再在该 cell 内原地解析 Entity 字段（2026-11-30 起；此前用 pooled scratch buffer）。不同 allocator 的两个 World 各自解析出自己的 id：`Contract_replay_resolves_entity_fields_in_target_cells_for_create_add_and_set`

**测试链接**：
- `tests/MiniArch.Tests/Core/FrameDeltaDeterminismTests.cs` → `Same_delta_sequence_into_two_fresh_worlds_produces_identical_state`
- `tests/MiniArch.Tests/PropertyBased/ReplayConvergencePropertyTests.cs` → `Two_worlds_replaying_same_placeholder_deltas_converge_each_frame`
- `tests/MiniArch.Tests/Core/NestedEntityComponentTests.cs` → 普通 Entity 字段与 placeholder 解析回归（旧 `Deferred_link_then_destroy_BOTH_endpoints_replays_cleanly` 属于退役层级场景）

**代码位置**：
- `src/MiniArch/Core/World.cs`（ReplayCore / EnsurePlaceholderMap / ResolveReplayCell；`PreScanForCapacity` 已删除）；`src/MiniArch/Core/World.EntityLifecycle.cs`（EnsureReplayReservation）
- `src/MiniArch/Core/EntityFieldResolver.cs`（ResolveInPlace）

### 与其他 C# ECS 库的确定性对比

| 库 | 确定性验证 | Soak 测试 | 多 host lockstep | PBT | LayoutKind 检查 |
|----|-----------|----------|-----------------|-----|----------------|
| **miniArch** | ✅ 10/10 维度 | ✅ 259 seed × 6.4M 帧 | ✅ 4 host 每帧 checksum | ✅ FsCheck | ✅ 已拦截 |
| Unity DOTS NetCode | ✅ 有（Predicted + Ghost） | ✅（Unity 测试套件） | ✅ | ❌ | N/A（绑定 Unity） |
| Friflo | ❌ 零 | ❌ | ❌ | ❌ | ❌ |
| Arch | ❌ 零 | ❌ | ❌ | ❌ | ❌ |
| DragonECS | ❌ 零 | ❌ | ❌ | ❌ | ❌ |
| fennecs | ❌ 零 | ❌ | ❌ | ❌ | ❌ |

**结论**：在纯 .NET / 开源 C# ECS 库中，miniArch 的确定性验证覆盖最广。

## 决策

- 库只保证同一输入下 World 状态 byte-level 一致；float 运算、System 执行顺序、外部输入时序与 FrameDelta 交换方的 schema handshake 是应用层责任（下表）。

### 确定性边界（应用层责任）

miniArch 的确定性保证**不覆盖**以下维度——这些是你们应用层的责任：

| 维度 | miniArch 的立场 | 你们需要自己做 |
|------|----------------|---------------|
| Float 运算确定性 | 不处理（直接存 IEEE 754 bytes） | 定点数 lib 或 deterministic math（如 `FixedPoint` struct） |
| 跨平台 float 精度 | 不保证（同 byte 格式但运算结果可能不同） | 整数运算或所有 host 同平台 |
| System 执行顺序 | 不约束（用户自己排序 Systems） | 确保 Systems 跨 host 同序 + 无 side effects |
| 外部输入时序 | 不约束（lockstep 要求输入帧对齐） | 网络层保证输入帧对齐 |
| 组件注册顺序 | v5 snapshot/canonical checksum 和默认 Query 的 archetype 顺序不依赖注册 id；FrameDelta wire/runtime signature 仍使用 registry id | 交换 FrameDelta 的 host 必须完成一致 schema handshake；v5 存档加载和默认 Query 不要求相同注册顺序 |

## 认知模型

- 理解这个模块时，应该把它看成：**miniArch 确定性保证的"审计报告"**——不是设计文档，是实证数据汇总。
- 最重要的抽象：
  - **Soak test**：长周期随机操作 + 双路径校验 → 发现 Submit/Replay 分歧
  - **CanonicalChecksum**：完整 v5 persistence payload（不含 empty archetypes）+ 字段级 codec + SHA-256 → 跨 host/注册顺序 byte-equal 比较
  - **三路 parity**：Submit/Replay 用 canonical persistence hash 收敛；Restore 可用 canonical 与 rollback/lockstep 投影（`Checksum()`）双重收敛
- 常见误解：
  - 「miniArch 处理了 float 运算确定性」——**错**。miniArch 直接存 IEEE 754 bytes，不转定点数。跨平台 float 运算确定性是应用层责任。
  - 「确定性 = 正确性」——**错**。Soak test 验证"同一输入 → 同一输出"，不验证"输出是否正确"（domain logic 的责任）。
  - 「LayoutKind.Auto 已被完全防御」——**对**（2026-07-10 修复顶层，2026-11-30 扩到任意深度），检查在原型构造（`ComputeElementSizes` → `ThrowIfManagedComponent`），所有存储路径（Create/Add/Submit/Replay/Clone/Load）都经过它。

## 入口

- 第一次读：本文档 → `kb-soak-test.md`（单 host soak 详解）→ `kb-lockstep-soak.md`（多 host lockstep soak 详解）
- 选型决策：本文档 + `kb-ecs-comparison.md`（性能对比）+ `kb-design-rationale.md`（设计哲学）
- 审计：本文档 → 各维度的"代码位置"和"测试链接"直接定位

### 引用措辞（供内部文档使用）

#### 短版

> miniArch 是目前纯 .NET / 开源 C# 生态中，唯一经过实证级 lockstep 确定性验证的 ECS 库。确定性审计 10/10 维度通过，含 259 seed × 6.4M 帧 soak test、多 host lockstep soak、三路 parity、FsCheck PBT、LayoutKind.Auto 拦截修复、以及 Query 迭代顺序契约。

#### 长版

> miniArch 的确定性保证覆盖 10 个维度：Entity ID 分配（LIFO free-list + shift-not-swap）、版本号（wrap-to-1）、Submit/Replay 顺序（Create→Ops→Destroy）、Sort/Dedup（无 ties）、Archetype byte layout（LayoutKind.Auto 拦截）、Varint/Hash（LEB128 + SHA-256 + CRC32）、CanonicalChecksum（v5 canonical traversal + 字段级 LE codec）、Soak 实证（259 seed × 6.4M 帧）、Placeholder E2E（两阶段 emit + 目标 cell 内解析）、**Query 迭代顺序（稳定类型身份集合顺序 + entity 存储顺序，含跨进程 AB/BA 存档回归）**。实证数据来自单 host soak（Submit vs Replay）、多 host lockstep soak（N host Replay 路径收敛）、三路 parity（Submit/Replay canonical 收敛 + Restore rollback 投影收敛）、FsCheck PBT、QueryOrderingTests 与 WorldSnapshotTests。B1-B6、LayoutKind.Auto 及跨 World 注册顺序影响 Query 的问题均已有回归。float 运算确定性、系统执行顺序、外部输入时序等应用层维度不在 ECS 库的覆盖范围内。

## 坑点

- **float 运算确定性是最大的外部风险**：miniArch 保证 byte-level 一致，但 `Position.X += Velocity.X * dt` 的运算结果在不同 CPU 上可能不同。你们必须自己处理这一点（定点数 / 同平台 / deterministic math lib）。
- **System 执行顺序是第二大风险**：miniArch 不约束 Systems 的执行顺序。如果两个 host 的 Systems 顺序不同，即使 ECS 状态一致，游戏状态也会 diverge。
- **组件注册顺序边界**：`ComponentRegistry.Shared` 的 id 仍按注册顺序分配，因此 FrameDelta 交换方必须完成一致的 component schema handshake。`WorldSnapshot` v5、`CanonicalChecksum` 与默认 Query 的 archetype 顺序改用稳定类型 identity，不因其他 World 的注册顺序不同而分歧；组件存储列和诊断中的运行时 ID 不是这一保证的一部分。

### Bug 驱动的确定性修复历史

| # | Bug | 根因 | 修复 | 发现方式 |
|---|-----|------|------|---------|
| B1 | `ApplyRawAdd` 重复 Add 抛异常 | Replay 路径无去重 | 当时内部路径改为覆盖写入；当前 public/CommandStream Add 已收紧为 strict Add（B1-B6 裁定见 `kb-code-review-findings.md`） | 单 host soak |
| B2 | `Clear` 不释放已取消 batch 实体 | Submit 路径跳过释放 | 始终释放 | 单 host soak |
| B3（层级能力已退役） | `ApplyHierarchyToWorld` 排序不同 | 字典 vs Entity.Id 排序 | 当时统一排序；对应关系实现/测试现已退役 | 单 host soak（历史） |
| B4 | `ApplyTypedAdd` 重复 Add 抛异常 | Clone+Add 路径 | 当时内部路径改为覆盖写入；当前公共语义是 strict Add | 单 host soak |
| B5 | Replay free-list 顺序分歧 | `RemoveFromFreeList` swap-remove 破坏顺序 | shift-not-swap | 单 host soak（boundary config） |
| B6 | Cancelled batch free-list 顺序分歧 | record 阶段按 destroy 顺序 push，wire 按 batch 创建顺序 emit | `AlignCancelledBatchFreeListOrder` | 单 host soak（boundary config） |
| — | LayoutKind.Auto 跨 host 分歧 | `ThrowIfManagedComponent` 不检查 layout kind | 增加 LayoutKind.Auto 拦截 | 代码审计（2026-07-10） |
