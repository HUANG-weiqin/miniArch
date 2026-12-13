---
title: Snapshot Persistence
module: MiniArch.Core Snapshot
description: Checkpoint v1 保行序追帧、WorldSnapshot v5 字段级 canonical 持久化（canonical 只含非空原型）、双 checksum 观察边界，以及 Clone/CaptureState 的职责分工
updated: 2026-12-13
---
# Snapshot Persistence

## 这个模块是干什么的

- `WorldSnapshot.Save/Load`：把完整 `World` 状态编码成可跨进程传输的 v5 字节流，并严格重建。
- `WorldSnapshot.SaveCheckpoint/LoadCheckpoint`：让新副本按物理行序恢复并追帧。
- `World.Clone()`：创建独立的内存副本，不经过持久化格式。
- `World.CaptureState/RestoreState`：为高频原地回滚保存绑定源 World 的 opaque lease。
- `Checksum()` / `CanonicalChecksum()`：分别观察回滚/lockstep 投影和完整 v5 持久化状态；两者都忽略空原型。`World.Checksum()` / `World.CanonicalChecksum()` 是**唯一**公开入口（2026-11-30 起 `WorldSnapshot.ComputeChecksum/ComputeCanonicalChecksum` 改为 internal）。
- **v5 格式哨兵（2026-11-30）**：`tests/MiniArch.Tests/Persistence/V5FormatSentinelTests.cs` + fixture `V5FormatSentinel.snapshot`（4118 B）钉住 Save 字节、`CanonicalChecksum` 与 `Checksum` 的绝对值。任何改变 v5 字节或两个 checksum 的改动都会使它失败；它是下文"原型顺序耦合"的唯一守卫。

## 架构

核心入口：

- `src/MiniArch/Core/WorldSnapshot.cs`：v5 与 checkpoint v1 共用的 writer/loader、字段计划、两个 checksum 的 internal 实现（公开入口在 `World`）。
- `src/MiniArch/Core/ComponentLayout.cs`：组件类型反射走查（字段枚举、`DynamicMethod` 字段偏移、托管/Auto 检测），持久化 plan、存储准入与 schema import 共用。
- `src/MiniArch/Core/WorldClone.cs`：内存克隆。
- `src/MiniArch/Core/World.cs`：slot version、location、free-list 与 reserved-count 重建桥接。
- `src/MiniArch/Core/Archetype.Storage.cs`：提供单个 component cell 的只读/可写 byte span；持久化层不会整列 raw copy。

### 四套状态复制机制

| 机制 | 产物 | 跨进程 | 主要用途 |
|---|---|---|---|
| `WorldSnapshot.Save/Load` | v5 canonical 字节流 / 新 `World` | ✅ | 规范存档、所有端一起重载 |
| `WorldSnapshot.SaveCheckpoint/LoadCheckpoint` | checkpoint v1 字节流 / 新 `World` | ✅ | 单端恢复，其他端不重载 |
| `World.Clone()` | 新的独立 `World` | ❌ | 分支模拟、长生命周期内存副本 |
| `CaptureState/RestoreState` | 绑定源 World 与 generation 的 value lease | ❌ | 高频原地 rollback |

四者的状态边界不同，不能互换：`Clone` 每次创建新 World；`WorldStateSnapshot` 包含内部数组并绑定来源；只有 `WorldSnapshot` 是持久化协议。

## 追帧检查点 v1（2026-12-12）

`SaveCore` / `LoadCore` 复用 v5 的 schema、字段编码、slot version、原型签名顺序、ordered free list、CRC32 与先验证后构造流程。差别：

- 起始 LE32 为 `0x4D414350`、版本 1，两种 reader 互拒。checkpoint 跳过 `CanonicalLayout.OrderById`，不生成行排序索引；每个非空原型按物理顺序写 ID 与各列，读端验证 ID 范围和全局唯一而不要求递增。v5 仍要求严格递增。
- 只用于已完成帧：`SaveCheckpoint` 在写流前拒绝 outstanding real-ID reservation；`LoadCheckpoint` 拒绝空原型以及没有归入活行或 free-list 的槽。空世界合法。两套 reader 都复制到 EOF，必须在传输层先限长；CRC 不是身份认证。
- checkpoint 不是 canonical 字节域，不能直接拿 payload SHA-256 当 `CanonicalChecksum`。为何需要它、外部状态/注册顺序、双校验与接管流程见 `kb-lockstep-playbook.md`、`docs/api.md` 的 Catching up a replica。回归：`LockstepCheckpointTests`、BulletLockstep Slice 10。

## v5 canonical 持久化

### 唯一字节域

定义 `P(World)` 为 `WriteSnapshot(ref sink, world, checkpoint: false)` 输出：

```text
P(World) = magic:LE32 + version(5):LE32 + canonical payload
Save     = P(World) + CRC32(P(World)):LE32
CanonicalChecksum = SHA256(P(World))
```

`Save` 与（internal）`ComputeCanonicalChecksum` 调用同一 traversal，只替换 sink：前者边写 stream 边累计 CRC，后者增量喂给 SHA-256。两者都不物化完整 snapshot payload。

v5 payload 依次包含：

1. initial archetype capacity（`World` 构造参数 `initialArchetypeCapacity`；2026-11-30 前称 chunk capacity，字段位置与字节不变）、slot count、schema count、archetype count、关系计数（固定 0）；
2. 每个 slot 的 version；
3. schema table：**非空 archetype 实际用到的**组件类型，含精确 identity 与 canonical schema shape；
4. **非空** archetype 的 signature、升序 entity id 与字段级 component values；
5. 无关系条目（布局保留，计数恒为 0）；
6. 保持实际 stack 顺序的 free-list entity ids。

free-list 不重复保存 version；它由 slot version table 唯一推导。runtime `_freeIds` 与 `WorldStateSnapshotPayload.FreeIds` 也都是有序 `int[]`，不再有 `RecycledEntity`/`FreeEntityEntry` 的冗余 version；数组元素由 8B 降为 4B，但不能据此声称整个 World 内存减半。顺序决定下一次分配，不能仅由 records 重建。v5 本来就保存全部 slot versions 与有序 free ids，wire 格式不变。reservation 也不单独保存，Load 在 live/free 状态就位后由 `slotCount - liveCount - freeCount` 推导。

空 archetype 不进 payload，也不贡献 schema。因此“曾创建后销毁某种组合”或“回退后残留空原型”不改变 canonical 内容。v5 字段布局保持不变：旧关系计数为 0 的文件仍可 Load，其余 wire 兼容；关系计数非零的文件在修改/构造 World 前明确拒绝，不能只跳过关系条目。需要保留旧关系先由旧版导出（`kb-hierarchy-runtime.md`）。旧 v5 payload 中的空原型条目仍能 Load，但重新 Save 会被规范化删除：旧存档单向可读，原始字节不保留。

### 与注册顺序无关的顺序

canonical traversal 不使用运行时 `ComponentType.Value`：

- schema：按精确 `Type.AssemblyQualifiedName` 做 ordinal 排序；identity 必须非空、唯一，UTF-8 最长 16 KiB；
- archetype：顺序等于 schema-index signature 的字典序。2026-11-30 起 WorldSnapshot 不再自行排序，而是直接按 `World.Archetypes`（`World.PublishArchetypeSnapshot` 用排序后的类型身份序列插入）过滤出非空原型；两种顺序在 AQN 身份下等价，字节不变；
- archetype 内 row：按 `Entity.Id` 严格升序；对应 column values 使用同一 row permutation；
- free list：不排序，保留 allocator stack 顺序，因为它决定下一次 id 分配。

因此，相同类型和完整持久化状态在不同进程、不同 component 注册顺序下产生相同 bytes/checksum。精确 assembly-qualified identity 仍意味着程序集名或版本发生变化属于 schema 变化，不承诺跨版本兼容；目标框架/CoreLib 版本变化也会改变 v5 字节，因为 schema shape 嵌入了字段类型的 AQN。

**原型顺序耦合（2026-11-30）**：v5 Save 与两个 checksum 的原型顺序现在委托给 World 的原型发布比较器（`World.QueryCache.cs` 的 `PublishArchetypeSnapshot`/`CompareTypeNameSets`）。改这个比较器（例如 AQN→FullName，会改变嵌套类型 `Outer+Inner` 的相对顺序）就会改变 v5 字节与 `Checksum()`，甚至让 Save 写出自己的 Load 以"签名非递增"拒绝的文件。唯一守卫是 V5 格式哨兵；任何改 World 原型顺序的改动（包括第二波的排序相关项）必须保持身份序，或重生成哨兵并提升格式版本。

### 字段级 canonical component plan

`WorldSnapshot` 以 `Type` 为 key，通过线程安全 cache（`ConcurrentDictionary<Type, Lazy<PlanLookup>>`，失败也缓存并以 `ExceptionDispatchInfo` 重抛）只构建一次 immutable `ComponentPlan`。首次构建使用反射发现 shape，并通过 `ComponentLayout.GetFieldOffset`（`DynamicMethod` + `ldflda`）取得当前 CLR 中真正的 managed field offset；稳态写/读仅执行缓存的 leaf operations，不做 per-component 反射、boxing 或分配。

持久化的逻辑字段集合与顺序：

- 所有 non-static instance fields，包含 private fields 与 auto-property backing fields；
- struct fields 按 field name 做 ordinal 排序，declaration order 不进入协议；
- nested unmanaged structs 递归展开；
- fixed buffer 与 `InlineArrayAttribute` 按声明长度展开元素；
- schema shape 记录 field name、declared/nested nominal type、primitive kind 与 fixed/inline length。

wire 规则：

- `bool` 固定 1 byte；Save 将任意非零 CLR 表示规范化为 `1`，Load 只接受 `0` 或 `1`；
- `sbyte/byte` 1 byte，`short/ushort/char` 2 bytes，`int/uint/float` 4 bytes，`long/ulong/double` 8 bytes；
- 所有多字节 primitive 都是 little-endian；
- enum 按 underlying primitive 编码；
- `float` / `double` 保留 IEEE bit pattern，不做数值归一化。

CLR alignment、实际 offset、pack、field declaration order、inter-field/tail padding 和 `Unsafe.SizeOf<T>()` 都不写入 wire/schema。offset 只用于在当前进程找到逻辑 leaf。因此两个 component 的逻辑字段相同但 padding bytes 不同，仍产生相同 snapshot bytes 和 checksum。

以下 shape 无 canonical 表示；若出现在**非空**原型中，会在 `Save` 写第一个 byte 前以 `NotSupportedException` 拒绝，Load 对应包装为 `InvalidDataException`。只属于空原型的组件类型不写入 schema，也不参与 shape 校验：

- pointer、function pointer、`IntPtr`、`UIntPtr`；
- open/by-ref/by-ref-like、含 managed reference 或其他非 closed-unmanaged shape；
- `LayoutKind.Auto`（2026-11-30 起任意深度的 Auto 已在存储准入 `Create`/`Add` 时被拒，持久化层这一条只剩防御意义）；
- `Nullable<T>`（字段或根；`EnsurePlanType` 以明确的 "unsupported Nullable type" 消息拒绝）；
- 任意实际 field range overlap（包括 overlapping explicit layout）；
- recursive value shape；
- 非法 fixed buffer / inline array layout 或长度。

不存在 raw-memory fallback。

### Schema shape 是兼容门禁

每个 schema row 保存：

```text
identityLength + exact AssemblyQualifiedName UTF-8
shapeLength    + canonical schema-shape bytes
```

Load 解析 identity 后为本地 `Type` 构建同一个 plan，并要求 identity 与 shape byte-equal。字段增删、字段名或类型变化、nested nominal shape 变化、fixed/inline 长度变化都会拒绝。单纯 padding、offset、pack 或 declaration order 变化不会改变 shape。

### 16 KiB 输出缓冲（2026-12-12）

`BufferedSink<TInner>` 在字段编码后合并小写入，**不改 v5、排序和校验范围**。每次调用独占 `OutputBuffer` 池租数组，正常结束显式冲出尾块再取 hash 或写 CRC；异常只归还，不重试。当时超大写入冲出前缀后直通，未涉及 `WorldDigest`；12-13 起仅内部哈希可直通，诊断也复用字段编码。下表为 `a81e3bb` → 12-12 版，单位 µs/次：

| 单原型 10k 实体 | Checksum | CanonicalChecksum | Save 到复用 MemoryStream |
|---|---:|---:|---:|
| ID 顺序 | 1893 → 549 | 2108 → 784 | 969 → 669 |
| 打乱后销毁一半再补满 | 1894 → 531 | 2585 → 1180 | 1408 → 1072 |

- 本机 .NET SDK 8.0.428，Release，affinity `0x5500`；两个组件各两个 int，打乱 seed 42。A/B/B/A/A/B 独立进程，预热 22 轮，轮换量 9 轮 × 5 次，取各组 3 个进程中位数的中位数。单独用计数流看 Save 写调用 60021 → 16；计时用普通 MemoryStream，不能按调用数推算加速比。两组世界 Save 全文件 SHA-256、两种 checksum 均逐项一致。
- 当时仍有分配（如 v5 排序索引），不代表零 GC。`V5FormatSentinelTests` 钉住绝对值；`SnapshotWriteBufferingTests` 覆盖脏缓冲、精确边界 ±8 B、独立 SHA/CRC、写流抛错与嵌套 Save。

### 2026-12-13 按列校验与 v5 行序

**结论**：不换 SHA-256、不减少校验范围、不引入写屏障或跨帧缓存。相对 `22328ec`，7 类世界的 `Checksum()` 加速 2.45–4.20×，`CanonicalChecksum()` 2.03–5.47×，v5 写复用内存流 3.57–17.21×。4 host 实际逐帧校验的整帧结果见 `kb-lockstep-playbook.md`；不要把 Save 倍率套到游戏帧上。

1. `ComponentPlan.IsNative` 只在小端、`nativeSize == wireWidth`、按协议顺序遍历的每个 leaf offset 都恰等于前缀宽度，且没有 bool 时成立。**相同大小不代表字节相同**。零宽 tag 无值字节。其他布局按 leaf 写，跳过 padding、归一化 bool，大端按 primitive 反转；宽度随 `LeafOp` 保存，不在每个 cell 重算。`WorldDigest` 的 `ValueCodec.Append` 也共用该判定；不支持的类型仍只有诊断可以回退到原始字节。
2. `Checksum`、v5 与 checkpoint 共用 `WriteRows`。物理序或已经按 ID 排好的列若符合上述条件，直接按 chunk 写活行前缀，遇空尾段停止；不能跨段当一段，也不能把死槽算进去。需要重排时，ID 与各列按同一组行号读取。slot versions 与物理 ID 分块写 LE32，变长字段后的目标地址可能未对齐。大块可直送内部 hash，不能把 World 底层存储交给用户 Stream；流写入经本次调用的 16 KiB 缓冲，CRC 覆盖全部 payload，最后另写 trailer。
3. v5 `CanonicalLayout.OrderById` 跨段检查递增性。只有乱序原型才租 `int[]`；若有乱序，按 ID 扫一次 slot 表，跳过空闲、预留和有序原型，把活 record 的行号写入对应排列。字典只用于定位，不按其枚举顺序输出。行序准备由逐原型比较排序变为 O(活行 + slots) 期望时间，**不含 schema/列排序**。极稀疏乱序世界也要额外扫 slots。只读填入的前缀，正常、异常及嵌套保存都按调用隔离归还；池可保留容量，不是常数空间。物理校验和 checkpoint 完全不构建行排列。

**固定工作量对照**：5700X3D，.NET SDK 8.0.428，Release，掩码 `0x5500`。同一 `LockstepFrame.Perf.dll --checksums`，只换 `MiniArch.dll`，6 对 AB/BA 独立进程，默认分层编译。报告进程中位数，单位 µs/次；[420 行 CSV](../docs/reports/2026-12-13-checksum-matrix.csv) 含分配与摘要。各案例的双 checksum、两种完整文件的 SHA-256 和独立 v5 payload 哈希均跨版一致。28 个运行时测项每项 6/6 对获胜。复现见 `kb-perf-harnesses.md`。

| 世界 | Checksum 旧 → 新 | Canonical 旧 → 新 | Save 旧 → 新 | Checkpoint 旧 → 新 |
|---|---:|---:|---:|---:|
| 32，三列 | 2.98 → 1.22 | 3.89 → 1.92 | 2.47 → 0.69 | 2.27 → 0.68 |
| 1 万，顺序 | 626.16 → 151.29 | 829.55 → 154.72 | 707.72 → 41.12 | 501.65 → 38.49 |
| 1 万，乱序 | 628.59 → 149.56 | 1344.57 → 245.68 | 1220.12 → 136.73 | 512.58 → 38.67 |
| 1 万，含 bool、padding、字段乱序 | 720.06 → 285.21 | 936.92 → 265.85 | 819.30 → 160.91 | 613.84 → 158.94 |
| 10 万 slots，1000 活 | 804.15 → 265.32 | 1517.83 → 464.19 | 1192.41 → 133.68 | 1177.55 → 132.38 |
| 2 万，128 B InlineArray 跨段 | 5256.42 → 1459.43 | 6020.80 → 1464.95 | 4983.73 → 311.60 | 4314.67 → 307.25 |
| 10 万，两原型乱序 | 5967.40 → 1453.95 | 15314.90 → 3177.05 | 14132.70 → 2161.85 | 4776.65 → 364.25 |

- 10 万乱序：当前线程稳态分配 `Checksum` 832 → 312 B，`CanonicalChecksum` 401424 → 1256 B，Save 401232 → 1096 B，Checkpoint 1056 → 880 B。仍有哈希对象、返回数组和布局元数据；冷池需另计。
- 分离成本：1 万顺序同一个 v5 payload 预制后只跑 `SHA256.HashData` 为 140.42 µs，完整 canonical 154.72 µs；乱序为 139.74 与 245.68 µs。预制数据只用于对照，实际实现流式编码。这个对照不是 `Checksum` 的精确下界，两种投影不同。两侧纯 SHA 吞吐差约 0–2%，没有归功于 SHA 算法。
- 守卫：`ChecksumColumnTests` 用独立 BinaryWriter 拼物理投影，覆盖乱序复用、含死尾跨段、原始 bool、padding、反序字段、tag 与两种往返；`SnapshotWriteBufferingTests` 的重入/失败世界也走租借排列。`V5FormatSentinelTests` 的原始 fixture 和期望值未改。

### 严格 Load 与往返不变量

`Load` 只接受 version 5；v3、v4 和未知版本都抛 `InvalidDataException`。处理顺序：

1. 把输入复制到单个 `MemoryStream` backing buffer；
2. 验证最小长度、magic、version 和覆盖整个 `P(World)` 的 CRC32；
3. 对 payload 做完整 dry validation（字段 plan 是唯一的类型准入门；2026-11-30 删除了重复的 `EnsureImportableComponentType` 二次检查与 `resolvedTypes` 集合——identity 严格递增且必须等于 plan identity，二者不可达）；
4. 只有全部合法后才注册 runtime component ids、创建 World 并反向执行同一 component plan；
5. 构造阶段异常时 dispose 部分 World，不发布半构造结果。

dry validation 覆盖有界 header counts、严格 UTF-8/identity、schema 顺序与重复、shape、archetype signature 顺序与重复、schema usage、row/id 重复和范围、component payload 长度与 bool wire、**非零关系计数明确拒绝**、free-list count/id/重复/live overlap，以及 trailing payload。

核心不变量：

```text
Save(Load(Save(world))) == Save(world)   // byte-for-byte
```

该不变量针对**当前版本自己写出的**快照（payload 已是 canonical）。对旧 v5 payload（带空原型条目），`Load` 成功但 `Save(Load(旧))` 会规范化掉空原型，因此只有幂等式 `Save(Load(Save(Load(旧)))) == Save(Load(旧))` 成立，原字节不保留。

CRC 只检测传输/存储损坏，不提供 schema migration 或兼容能力。Save 对 stream I/O 失败不承诺事务性回滚；调用方若需要原子文件替换，应先写临时文件再 rename。

## Checksum 双模式

| API（唯一公开入口） | 观察边界 | 适用场景 |
|---|---|---|
| `world.Checksum()` | slot versions、非空 archetypes、按物理 row 保持 entity-to-component 关联的字段值；排除 initial archetype capacity、空 archetype、free list | 同 mutation/replay 路径的 rollback parity；保留物理 row 投影 |
| `world.CanonicalChecksum()` | 精确 `SHA256(P(World))`：initial archetype capacity、全部 slot versions、非空 archetype 及其 schema、固定为 0 的关系计数、有序 free list | 判断完整持久化状态是否一致；跨进程/注册顺序比较 |

`Checksum()` 保留 path-sensitive 行为：archetype 内 entity id 与 component values 都按同一物理 row 顺序写入，因此不会丢失“值属于哪个实体”的关联。逻辑值相同而 storage history 不同的 worlds 仍可能得到不同结果。它与存档共用字段计划，只有证明内存与字段编码逐字节相同的列才能直接哈希。

`CanonicalChecksum()` 仍包含 initial archetype capacity、所有 slot versions、固定为 0 的关系计数与有序 free list，所以它不是“忽略存储形状的业务逻辑等价”hash；但它**不观察空 archetype**：只收录 `EntityCount > 0` 的原型及其用到的 schema。于是 `RestoreState`（或先创建后销毁某种组合）留下的空原型不会改变 canonical 结果，回退后的 World 与从未回退过的 World 在 canonical 口径下内容一致，rollback parity 对两个 checksum 都成立。两者仍不可互换：`Checksum()` 保留物理 row 投影并排除 free list。

两个 checksum 都使用 SHA-256；它们不能替代版本/schema 协商，也不保证应用层 float 运算跨平台确定。两者是两个观察概念（物理投影 vs 逻辑持久化状态），2026-11-30 审阅明确保留二者（X01 未做），只删除了 `WorldSnapshot` 上重复的公开静态入口。

诊断工具与 checksum 共用"值相等"的定义：2026-11-30 起 `WorldDiff` 在 raw 字节不等时经同一 `ComponentPlan` 比较值、`WorldDigest` 用 canonical 值流式哈希，因此只差 padding 或 bool 原始字节的两个 World 在 diff/digest/checksum 三处一致（见 `kb-ecs-diagnostics.md`）。

## WorldStateSnapshot 生命周期

- `World._stateSnapshotPool` 只池化大数组 payload；公开 `WorldStateSnapshot` 是 readonly value lease，保存 payload 引用与 capture generation。
- `CaptureState()` 从池取 payload 或冷启动创建，递增 generation 并填充数据。
- `RestoreState(lease)` 校验 payload 存活、generation 与 source World；恢复后清理并归还池。
- `lease.Dispose()` 丢弃 checkpoint 而不恢复；default、已消费或 stale lease 是幂等 no-op。
- value lease 必须携带 generation：若复用公开 class handle，旧引用会与新引用别名同一对象，无法阻止 ABA。
- 池化 backing arrays 必须保存 capture 时的逻辑长度；Restore 不能把较大 capacity 当作有效数据。
- `IsRecycled` 对 default、已 Restore/Dispose、stale generation 或来源 World 已 Dispose 的 lease 返回 `true`。

- 支持多帧 rollback window：覆盖 ring slot 前先 `Dispose()` 未消费 lease；一轮 warm-up 后相同深度的 capture/restore/dispose 可复用 payload。
- payload 缓冲按倍增增长（2026-11-30）：Records/FreeIds 与 backup entry 的实体/数据缓冲经 `WorldStateSnapshotPayload.GrowDiscarding<T>` 至少翻倍并丢弃旧内容；`ArchetypeBackups` 不翻倍，只在原型数增加时保留式扩到恰好 `_archetypes.Count`（entry 与原型一一对应）；因此 ring 跟着增长中的 World 时分配是摊销的（`CaptureState_amortizes_payload_growth_while_the_slot_table_grows`），代价是每个 pooled payload 最多保留约 2× slot 数。
- 公开 `IsRecycled` 由 lease generation 与源 World 是否已 Dispose 派生（payload 内的 `IsRecycled` 标志已删除，`EndLease` 推进 generation）。`RestoreState` 中不可达的 resize 分支已删除。
- payload 每个原型一条 packed backup：只含活行（实体按行序，再各列行数据首尾相接），flat 与 chunked 同一格式，拷贝量随活实体而非原型容量增长。entry i 固定对应 `_archetypes.Values` 的第 i 个原型（只追加），空原型记 `Count=0`，因此原型空/非空切换时池化缓冲不换形状、稳态仍 0 分配（2026-11-30，`BUG_CaptureState_stays_zero_alloc_when_an_archetype_toggles_empty`）。
- `RestoreState` 不重扫 slot 表：Capture 已拒绝 reservation，恢复后直接置 `_reservedCount = 0`（`Debug.Assert(CountReservedSlots() == 0)`）；只清 `_replayMapCount`，保留 placeholder map 数组供下一次 Replay 复用。
- `RestoreState` 先将各原型实体数清零、再恢复快照中的活原型；原型对象仍留在 `_archetypes` 中，所以创建实体用的原型缓存保持有效：预热后“拍快照 → 用多种组合 Create/Destroy → 退回 → 再 Create”的稳态分配为 0 字节。`World.Reset` 已于 2026-10-05（`08d507a`）删除；它当时会整体清空并作废该缓存，现在 Load/Clone 直接新建 World，`Dispose` 清状态。

```csharp
var ring = new WorldStateSnapshot[8];
for (var i = 0; i < ring.Length; i++)
{
    ring[i] = world.CaptureState();
    Simulate();
}

world.RestoreState(ring[3]);
ring[4].Dispose();
```

`WorldStateSnapshot` 不包含 `CommandStream` pending batch、typed stores、placeholder sequence。

### 大世界回滚取舍（2026-12-12）

保留 packed 全量快照，不加 COW 或写屏障。`RollbackState.Perf -- --scale` 本机 Release，峰值 50 万槽，8 份冷窗口；耗时只看量级：

| 场景 | Capture / Capture+Restore µs | 窗口保留 MiB | 活列变化页占比 |
|---|---:|---:|---:|
| 全员移动 | 822 / 1702 | 167.85 | 28.6% |
| 0.1% Health 写 + 2 删 2 建 | 1081 / 2004 | 167.85 | 9.3% |
| 回落到 1 万存活并移动 | 244 / 566 | 78.13 | 28.6% |

逐 chunk 逐列按 4 KiB 分页，统计内容不同的页覆盖的活字节，不含 slot/free-list；不等于实际写入次数或可得加速。稀疏写仍改变 Health 列约 64% 页；可写 Span 取得时无法知道真正写了哪些页。高水位时每份估计 9.77 MiB，记录与 free-list 约 9.50 MiB，列级 COW 对此无效。共享槽表也需要覆盖每条结构写路径及租约生命周期，未实测净收益前不引入。

### 公开合同：Capture 的 reservation 边界与 Restore 的命令时间线

以 `docs/api.md` 的 [Rollback contract](../docs/api.md#contract-commandstream-frames-across-capturestate-and-restorestate) 为调用方合同。`CaptureState()` 只在 World 仍有 real-id reservation（`_reservedCount != 0`）时抛 `InvalidOperationException`；它在租借 pooled payload 之前拒绝，不回收已有 snapshot。纯 Set、deferred-only、已取消且不占用 reservation 的 draft 可以捕获，但 `WorldStateSnapshot` 不保存它们。

成功的 `RestoreState()` 推进 World 的命令时间线，不把该时间线写入 snapshot/wire。已有录制帧若带旧时间线，`Validate`、`Submit`、`Snapshot`、`SnapshotInto`，以及继续预留/Clone/取消 pending entity 会拒绝；普通 existing-entity Add/Set/Remove 仍可 append，但不能使旧帧可消费，即使目标实体仍存活也不能重放旧 intent。空 stream 可继续使用；失败或空操作不会把一个空 stream 绑定到旧时间线。`Clear()` 检测旧帧后只丢弃本地 buffers，不再向已恢复 World 释放旧 reservation，因此同一 stream 可清理后重新录制，而不必重新构造。`Snapshot` → `Clear` → own `Replay(delta, resolveSlots: true)` 可在历史兼容时解析本 stream 追踪的 slots。

（async submit+snapshot 已于 2026-11-30 删除，不再有跨 `RestoreState()` 的在途编码 worker。）显式 Replay 历史 delta 仍允许，是否与当前 World allocator/历史兼容由调用方保证；跨 Restore 保留的 `Entity`、ref、span、`EntitySlot.Value` 不保证安全。

旧版 2026-09-27 的外部 probe 曾复现旧 stream 静默重放与 stale `Clear()` 重复释放；那是添加时间线/安全清理之前的历史缺陷，不是当前行为。World 侧仍能恢复 `Checksum()` / `CanonicalChecksum()` / alive 集 / free-list 顺序；restore 留下的空 archetype 不进 canonical 内容。

## 决策

- 持久化的 owner 是逻辑字段，不是 `Chunk._data`；raw bytes 同时携带字段值与 CLR padding，不能作为稳定协议。
- stable identity 和 schema shape 都是协议的一部分；runtime component id 仅用于本进程 storage。
- Save、Load、canonical checksum 共用一个 component plan；Save 与 canonical checksum再共用一个 world traversal，避免两个“canonical”定义漂移。
- 收录 allocator 状态（全部 slot versions、有序 free list）与 initial archetype capacity，因为目标是精确持久化/重存字节稳定，而不是只表示活实体；runtime free list 只存 id，`TryTakeFreeId` 以 record 核代际和栈位置。空闲 RowIndex 不单独写入 v5 或 checkpoint；Load/Clone 由有序 id 重建，内存 Capture/Restore 随 records 复制。但不收录空 archetype：空原型不承载活数据，它的存在只反映创建/回退历史，写进协议会让内容相同的世界产生不同存档字节。
- v5 是破坏性替换，不保留 v3/v4 reader：错误地“兼容”旧 raw 格式会重新引入 padding 与注册顺序依赖。
- ~~`ComputeChecksum` 公共签名保留~~（**2026-11-30 推翻**）：`WorldSnapshot.ComputeChecksum/ComputeCanonicalChecksum` 是 `World.Checksum()/CanonicalChecksum()` 的第二个公开入口，按"概念唯一"改为 internal（破坏性变更）。`Checksum()` 仍只保留原有观察投影，其 component bytes 也必须 canonical。
- v5 字节由格式哨兵钉住（`V5FormatSentinelTests`）：世界 `new World(initialArchetypeCapacity: 4)`（wave 2 只改了命名参数，金标准字节与 fixture 未动），4 个非空原型乱序创建、物理行序 ≠ id 序、回收 slot 版本 > 1、free list `[14,4,0,2]`、毒化 padding 与 0xFF bool，覆盖 enum/InlineArray/fixed buffer/嵌套 struct/全部 primitive；同时断言 `CanonicalChecksum == SHA256(save[..^4])` 与 CRC，并有 Load 回环测试（ids/versions/值/free-list 顺序/下一次分配）。**重生成规则**：只在有意改变格式时重生成（设置 `MINIARCH_V5_SENTINEL_OUT` 导出当前字节），并同时提升格式版本；升级目标框架/CoreLib 会改变字节（schema shape 嵌入字段类型 AQN）。
- `ComponentSchema.Export/Import` 保留（2026-11-30 所有者决定；审阅曾提议删除并一度删掉，已原样恢复）。Import 的托管检查与存储共用 `ComponentLayout.IsManaged`（因此接受指针字段 struct），显式拒绝 `Nullable<T>`/`void`；名称长度用 BCL `Read/Write7BitEncodedInt`（字节不变）。

## 认知模型

- `WorldSnapshot v5` 是“**逻辑字段协议 + 完整 World 状态机快照**”，不是 runtime chunk 内存镜像。
- `ComponentPlan` 是 Type 到 `(schema shape, ordered primitive leaves)` 的不可变编译结果。
- CLR field offset 只回答“当前进程去哪里取/写值”；wire order 由 schema 决定，两者不能混为一谈。
- `CanonicalChecksum` 是 Save payload 的另一种 sink，不是独立实现的近似 hash。

## 入口

- `src/MiniArch/Core/WorldSnapshot.cs`
- `src/MiniArch/Core/Archetype.Storage.cs`
- `src/MiniArch/Core/World.cs`
- `tests/MiniArch.Tests/Persistence/WorldSnapshotTests.cs`
- `tests/MiniArch.Tests/Persistence/V5FormatSentinelTests.cs`（+ `V5GoldenComponents.cs`、fixture `V5FormatSentinel.snapshot`）
- `tests/MiniArch.Tests/Core/HardeningEdgeCaseTests.cs`
- `tests/MiniArch.Tests/CrossFeatureParityTests.cs`
- `tests/MiniArch.Tests/Core/SubmitReplayRestoreParityTests.cs`
- `tests/MiniArch.Tests/Core/RestoreCreateArchetypeCacheTests.cs`

## 坑点

- 不要通过清零 padding 来“修复”持久化；padding 根本不属于协议。
- 不要在 snapshot schema/order 中写 `ComponentType.Value`；它由进程内注册顺序分配。
- 不要根据“World 里是否存在空原型”推断 `CanonicalChecksum` 会变——canonical 忽略它们；也不要把 canonical 当成“忽略存储形状的 hash”，initial archetype capacity、slot table 与 free-list 顺序仍严格观察。
- 不要通过 `Add/Set/Remove` 回放 Load；必须直接重建 slot、archetype row 与 allocator 状态。
- schema identity 变化会使旧文件不可读；v5 没有 migration registry。需要迁移时由应用在 MiniArch 边界外显式转换。
- **发版即改 checksum**：带 `Entity` 字段的组件，其 schema shape 嵌入 `MiniArch.Entity` 的 AQN（含 MiniArch 程序集版本），组件自身的 identity 也含宿主程序集版本。所以同一份状态在 MiniArch 8.0.0 与 8.1.0 下 `CanonicalChecksum` 不同，Save 字节也不同（2026-12-05 实证：byte oracle 4800 帧 FrameDelta 字节全同、checksum 全变；用旧的 oracle 程序集配当前库的 8.0.0 构建，checksum 与旧参考逐帧相同）。跨提交比对 checksum 的参考文件在版本号变化后要重生成；做这种对照时不要用全局 `-p:VersionPrefix=...`，它会连带改掉测试程序集自身的版本。
- `struct` 不等于可持久化：managed references、native pointers、overlap 和 AutoLayout 都会被拒绝（Auto 在任意深度于存储准入即被拒，包括 `DateTime`/`ValueTuple` 字段）。
- 不要改 World 的原型发布比较器而不看 V5 格式哨兵：v5 字节与 `Checksum()` 的原型顺序直接取自它。
- Load 是不可信输入边界；任何新字段都要同时加入 dry validation、construction 和 Save→Load→Save 回归。
- `RestoreState` 只恢复 World，不恢复任何 `CommandStream` buffers；旧帧由命令时间线拒绝，必须 `Clear()` 丢弃后才能复用 stream（合同见 `docs/api.md` 的 Rollback contract 段）。
- 不要把跨 Restore 的旧 `Entity`、ref、span 或 `EntitySlot.Value` 当作已验证身份；历史 delta 的显式 Replay 也需要相容的 World 历史。
- 无层级的旧 v5 存档（关系计数为 0）仍可 Load；非零关系计数必须在构造 World 前拒绝，不得静默丢弃。若要保留旧关系，先用支持层级的旧版导出并显式迁移，见 `kb-hierarchy-runtime.md`。
- 旧 v5 存档中的空原型条目仍可 Load，但重新 Save 会被规范化删除：单向可读，原始字节不保留。需要“旧字节仍原样重存”的链路必须两端都用同一版本。
