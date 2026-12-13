---
title: MiniArch.Diagnostics 诊断工具
module: MiniArch.Diagnostics
description: ECS 世界的状态诊断工具集：比对、校验、检查、探查；值相等与 checksum 同一定义（字段 plan），validator 每个不变量一个 code
updated: 2026-12-13
---

# MiniArch.Diagnostics 诊断工具

## 这个模块是干什么的

- 这个模块负责：
  - 提供纯函数式的 ECS 世界诊断工具，不依赖外部库
  - `WorldDiff.Compare()` — 两个世界按 slot 逐 entity 比对，锁定 divergence 位置
  - `WorldValidator.Validate()` — 世界内部结构性不变量检查
  - `EntityDump.Describe()` — 单个 entity 的状态报告（组件类型/值）
  - `WorldDigest.Compute()` — 按状态域（occupancy、free-list、组件类型、archetype）分桶的 SHA-256 哈希，用于快速缩小 checksum mismatch 范围
- **结论（2026-11-30）**：诊断与 checksum 对"组件值相等"使用同一定义——持久化字段 plan（忽略 padding，任意非零 bool = true）；`WorldDigest` 与组件注册顺序无关；validator 的每个 issue 都是错误，每个违规不变量一个 `ValidationCode`，合法的 pending reservation 不报告。
- 这个模块不负责：
  - 不负责网络层序列化/反序列化
  - 不负责 UI 展示（所有输出是纯数据 + `ToString()`）
  - 不负责热路径性能优化（诊断工具默认不优化，按需调用）
  - 不修改世界状态（所有操作只读）

## 架构

- 核心组成：
  - `WorldDiff.cs` — 两世界比较，输出 `WorldDiffResult`
  - `WorldValidator.cs` — 不变量检查，输出 `ValidationResult`
  - `EntityDump.cs` — 实体状态探查，输出 `EntityReport`
  - `WorldDigest.cs` — 分域哈希，输出 `WorldDigestResult`
  - 结果类型在各自独立的 `*Result.cs` 文件中（`WorldDiffResult` 在 `WorldDiff.cs` 内，其余均独立文件）
- 数据流：
  - 所有工具是纯函数（`static` 方法），输入 `World`，输出不可变结果
  - `WorldDiff`：每个组件先做 raw `SequenceEqual` 快路；不等时经 `WorldSnapshot.ValueCodec`（缓存的 `ComponentPlan`，非抛出查找）比较值，无 plan 的类型退回 raw 比较
  - `ValueCodec.Append`：经字段计划证明原生布局与 wire 逐字节一致时直接 AppendData；其他受支持类型走 `WriteCell` 与 128 B 栈缓冲，任意非零 bool 归一化。只有无 plan 的诊断场景退回 raw。判定条件见 `kb-snapshot-persistence.md`。
  - `WorldDigest`：`IncrementalHash`（SHA-256）流式计算，不再整世界缓冲进 `MemoryStream`。类型按 AQN identity 排序；`PerComponent` 按 entity id 顺序哈希 identity 字节 + canonical 值；`PerArchetype` 按非空原型稠密 ordinal、原型内物理行顺序；`HashBuilder`/`DigestHelper` 已删除

## 决策

- **同一程序集**：Diagnostics 放在 `src/MiniArch/Diagnostics/` 目录下，与核心代码同程序集，可以直接访问 `internal` 类型（`EntityRecord`、`Archetype` 等），无需 `InternalsVisibleTo`
- **Namespace 即文档**：`MiniArch.Diagnostics` 命名空间本身就传达了"这是 debug 工具"的信息，热路径代码不会意外引用
- **（2026-11-30 推翻）`HashBuilder` 替代 `IncrementalHash`**：原理由是"`MemoryStream` 更简洁"，但它把整世界缓冲在内存里、用宿主字节序 `BitConverter`、按运行时 `ComponentType.Value` 与 `FullName` 排序（结果随注册顺序变化），还哈希 raw 字节（padding/bool 0xFF 造成与 checksum 相反的结论）。现改为 `IncrementalHash` 流式 + canonical 值 + identity 顺序。digest 只用于诊断、从不持久化，所以数值变化可接受
- **值相等跟随持久化（2026-11-30）**：`WorldDiff`/`WorldDigest` 与 `Checksum()`/`CanonicalChecksum()` 共用 `ComponentPlan` 的值语义，否则"checksum 相等但 diff 报 `ValueDifferent`"会把排查引向错误方向（`BUG_WorldDiff_*` / `BUG_WorldDigest_*_like_the_checksums`）
- **validator 结果形状（2026-11-30）**：删除 `ValidationSeverity`、`ValidationCategory` 与 `ValidationIssue.Severity/Category`；`ToString()` 为 `"{Code}: {Description}"`。`ValidationCode` 每个违规不变量一个：`RecordRowMismatch`、`SlotCollision`、`FreeListOutOfRange`、`FreeListOccupied`、`FreeListInvalidVersion`、`FreeListDuplicate`、`DuplicateEntityId`、`ReservedCountMismatch`（原 `OrphanedSlot` 拆成前三类之一，`SlotCapacityWarning` → `ReservedCountMismatch`，不可达的 `ArchetypeEntityCount` 删除，**枚举值重新编号**）。`ThreadStatic` scratch、`SlotCollision`、`DuplicateEntityId` 保留（P6 未做）
- **删除的报告成员（2026-11-30）**：`EntityReport.Archetype` 与 `Diagnostics.ArchetypeInfo`（`Components` 已列出组件类型）；`ComponentInfo.RawBytes` 改为非可空 `byte[]`、`SizeBytes => RawBytes.Length`；全局统计 `WorldStats`/`World.GetStats()` 删除，用 `World.EntityCount`/`EntityCapacity`/`GetArchetypeStats().Length`
- **结果不可变**：列表字段用 `ReadOnlyCollection<T>` 包装；公共签名必须保留 `byte[]` 的 hash/raw bytes 通过 getter 返回 defensive copy，hash 字典同时深复制 value array，不能只用 `ReadOnlyDictionary` 包装可变数组
- **确定性边界**：各 domain hash 按其声明的稳定顺序计算；`WorldDigest.Total` 有意包含 physical archetype row order，因此只保证相同内部布局 → 相同输出，不代表任意“逻辑等价”world 都同 hash。`PerArchetype` 的 key 是**非空原型的稠密 ordinal**（0 起连续），前导空原型不再整体平移 key。
- **Validator 必须双向取证**：entity record↔archetype row 从两种独立表示互相校验；不能从同一表读两次后把结果当成 bidirectional proof。原层级诊断及其关系域已随内置层级退役（见 `kb-hierarchy-runtime.md`）。
- **free-list 版本观察仍保留**：World free-list 仅保存有序 id 后，`WorldDiff.FreeListDiff.VersionMismatch` 与 `WorldDigest.FreeListHash` 仍从对应 `EntityRecord.Version` 取得代际；只删冗余内部表示，不删公开诊断合同。`FreeListAndDestroyScratchTests` 覆盖此边界。

## 认知模型

- 理解这个模块时，应该把它看成：checksum 不一致之后的定位工具链。`Checksum()`/`CanonicalChecksum()` 只回答"是否一致"；`WorldDigest` 按状态域缩小范围，`WorldDiff` 定位到 slot / 实体 / 组件，`EntityDump` 看单个实体；`WorldValidator` 不比较两个 World，只查一个 World 内部是否自洽。
- 这个模块里最重要的抽象是：
  - 状态域：occupancy、free-list、组件、archetype。digest 与 diff 都按域切分，按需只比需要的域。
  - 值相等：持久化字段 plan 下的值相等，与 checksum 是同一个定义。
- 常见误解：
  - "digest 相等就是逻辑等价"：`Total` 含物理行序，见坑点。
  - "validator 的 issue 有轻重之分"：2026-11-30 起每个 issue 都是错误，合法状态不报告。

## 入口

- 第一次读或加功能，先看：
  - `src/MiniArch/Diagnostics/WorldDiff.cs`：最复杂的工具，理解了它就能理解其他三个
  - `tests/MiniArch.Tests/Diagnostics/`：测试文件展示每种工具的最常用场景

## 坑点

- `WorldDiff.Compare()` 需要两世界都处于 quiescent 状态（无 pending CommandStream 保留，读 `World.ReservedCount`），否则抛出 `InvalidOperationException`
- `Signature` 类型没有 `[i]` 索引器，需要使用 `.AsSpan()` 才能按索引访问
- `Position`/`Velocity` 等测试组件在各测试文件中各自定义为 `file readonly record struct`，不是共享的
- `WorldValidator` 不报告合法的 pending reservation（2026-11-30 起；推翻原"slot > occupied + free 时发 Warning"）：只检查 `slot count == occupied + free + reserved`，不等时报 `ReservedCountMismatch`。因此 `CommandStream.Create` 之后、提交之前 `IsValid` 为 true（`Pending_reservations_are_legal_state`）
- `ValidationCode` 的整数值在 2026-11-30 重新编号（例如 2 原是 `FreeListOccupied`、现为 `FreeListOutOfRange`）；持久化或日志里的整数码要按名字迁移
- `WorldDigest.Total` 包含 `PerArchetype` 物理 row-order hash；batch destroy 与普通 loop 可能得到相同 entity state / free-list / component values 但不同 dense storage row order。精确比较 v5 persistence state 可用 `World.CanonicalChecksum()`；它会忽略 row order/CLR padding 和空原型，但仍观察 initial archetype capacity（原称 chunk capacity）、全部 slots 和 free-list 顺序。若这些持久化细节允许不同，应使用 `WorldDiff.Compare()` 与所需的 Occupancy/FreeList/PerComponent 域，不要把 canonical hash 当成纯业务逻辑 hash。
- `WorldDigest.PerArchetype` / `Total` 忽略空原型（`PerComponent` 同样跳过）；但 key 编号只按非空原型稠密递增（identity 顺序），所以“新增一个空原型”不会再让既有 key 整体错位，而“改变非空原型集合”仍会。
- 2026-11-30 前保存的 digest 值与现在的不可比（canonical 值 + AQN 身份 + 新哈希流）；digest 只在同一版本内对比。
- `EntityDump.Describe` 仍有自己的内联 liveness 判断（按 `records.Length` 而非 slot 数检查范围），尚未迁到 `World.TryGetLocation`；结果正确，但是第二份谓词（后续清理候选）。
- `WorldDigestResult` 与 `ComponentInfo` 的 byte-array getter 每次返回副本；Diagnostics 本就不是热路径，不要缓存并期待引用相等，按内容比较。
