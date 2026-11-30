---
title: Chunk 存储
module: MiniArch.Core
description: Archetype 存储架构 — 单块模式（至多一段）和分段模式（超过一段自动晋升），包括 SoA 布局、跨段 swap-remove、chunk 布局一致性、查询分段迭代
updated: 2026-11-30
---
# Chunk 存储

## 这个模块是干什么的

- ChunkView（public）是 Archetype/Segment 的**只读 readonly struct 视图**
- 在**单块模式**（`_segments` 为 null，即 `!IsChunked`）下，一个 Archetype 对应一个 ChunkView
- 在**分段模式**（`_segments` 非 null，即 `IsChunked`）下，每个 Segment 对应一个 ChunkView
- 真正的存储（`_data: byte[]`、`_entities: Entity[]`、列偏移、元素大小等）全部直属于 `Archetype`
- 存储操作代码在 `Archetype.Storage.cs` partial 文件中

## 架构

**结论（2026-11-30）**：flat 存储恒不超过一段（`_capacity <= _segmentCapacity`）；超过一段就晋升为分段，且晋升只产生一段。因此**非空 chunk 布局只取决于峰值行数**，与行是逐行创建、Submit、Replay、Clone 还是 Load 分配无关（`ChunkLayoutParityTests` 钉住）。空的尾部段是历史产物（段不回收），不属于这条不变量；并行分区跳过它们。

### 2.1 两种模式

**单块模式**（默认，零额外开销）：
```
  _entities: Entity[]
  _data: byte[]
  容量: 构造时 min(capacity, segCap)；翻倍，目标超过 segCap 即晋升
```

**分段模式**（超过阈值后自动切换）：
```
  _segments: Segment[]
  Segment {
      Entities: Entity[]
      Data: byte[]
  }
  // 段内行数不存储：GetSegmentCount(i) = clamp(_count − i·segCap, 0, segCap)
```

### 2.2 阈值

```csharp
// 每段目标 2 MB，实体数根据组件大小动态计算（Archetype.ComputeSegmentEntityCapacityForSize）
const int TargetSegmentBytes = 2 * 1024 * 1024;
var target = BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, TargetSegmentBytes / perEntityBytes));
var safeByArray = 1u << BitOperations.Log2((uint)(ArrayMaxLength / perEntityBytes));
SegmentEntityCapacity = checked((int)Math.Min(target, safeByArray));
// perEntityBytes == 0 → 65536；容量总是 2 的幂，没有 16 下限；target 至多 2^21 行，无需额外上限
// 例：Position (8 bytes) → 262144 entities/segment；Position+Velocity (16 bytes) → 131072 entities/segment
```

**容量与晋升规则**（`Archetype` ctor + `EnsureCapacity`）：

```csharp
ctor:          _capacity = Math.Min(capacity, segCap)      // World 的 chunkCapacity 只是初始提示，夹到一段
EnsureCapacity(required):
    if (!IsChunked)
        newCap = Math.Max(required, _capacity * 2)
        if (newCap <= segCap) { GrowFlat(newCap); return; }
        ConvertToChunked()                                  // 恰好一段
    GrowChunked(required - Capacity)                        // 只追加需要的段
```

- 修复前（S1/C1）：ctor 按 `chunkCapacity` 直接分配（`chunkCapacity: 1<<20` 时首个实体就占满容量，2048 B 组件 checked 乘法溢出）；晋升只看当前容量 `_capacity * 2 > segCap`，批量 `EnsureCapacity(n)`（Clone、Load、Replay 预扫描、CreateMany）能把 flat 长到超过一段，之后 `ConvertToChunked` 一次切出多段，于是同样的行数在不同路径上得到不同的 chunk 划分（例：逐行 `[256, 45]` vs 批量 `[301]`）；晋升后 `GrowChunked(required - _count)` 还会多分配一段。回归见 `kb-code-review-findings.md` 2026-11-30 条。
- 组件类型只在构造时校验一次（`ComputeElementSizes` → `_elementSizes`），增长路径不再重复校验或分配临时 `int[]`。

### 2.3 行号映射

- **单块模式**：行号 = 直接数组索引
- **分段模式**：`GetSegmentAndLocal(globalRow) = (globalRow >> _segmentBitShift, globalRow & _segmentMask)` → 段索引 / 段内行。段容量是 2 的幂，因此用 shift/mask，不是除法
- `EntityRecord.RowIndex` 始终存全局行号，不变

### 2.4 存储相关文件

- `Archetype.cs`：字段、`Segment` 内部结构体、常量
- `Archetype.Storage.cs`：存储操作（EnsureCapacity、AddEntity、RemoveAt、组件读写等）
- `ChunkView.cs`：public readonly struct 视图，非分段下包裹 Archetype，分段下包裹 Segment
- `Core/QueryCache.cs`：内部查询实现，分段下每个 Segment 产生一个 ChunkView

### 2.5 ChunkView 的分段适配

```csharp
// 简化示意；真实实现含切片重载与 DEBUG 断言，见 ChunkView.cs
// segmentIndex == NonChunkedSegmentIndex(-1) 表示单块模式，>= 0 表示分段模式中的特定段
internal ChunkView(Archetype archetype, int segmentIndex = NonChunkedSegmentIndex)
public int Count => _rowCount >= 0
    ? _rowCount
    : _segmentIndex >= 0 ? _archetype.GetSegmentCount(_segmentIndex) : _archetype.EntityCount;
public Span<T> GetSpan<T>() where T : unmanaged
{
    Span<T> full;
    if (_archetype.IsChunked)
        full = _archetype.GetSegmentComponentSpan<T>(_segmentIndex, colIdx);
    else
        full = _archetype.GetFlatComponentSpan<T>(Component<T>.ComponentType);
    return _rowCount >= 0 ? full.Slice(_startRow, _rowCount) : full;
}
```

## 分段存储细节

### 3.1 ConvertToChunked（统一拷贝路径，恰好一段）

当 flat 的增长目标 `max(required, 2·_capacity)` 超过 `SegmentEntityCapacity` 时由 `EnsureCapacity` 调用。flat 恒不超过一段，所以所有活行都进入 segment 0：

```csharp
ConvertToChunked():
    Debug.Assert(_count <= _segmentCapacity)
    (segOffsets, segBytes) = ComputeColumnLayout(_elementSizes, _segmentCapacity)
    segment = new Segment { Entities = new Entity[segCap], Data = GC.AllocateArray<byte>(segBytes) }
    Array.Copy(_entities, segment.Entities, _count)
    CopyFlatColumnsTo(segment.Data, segOffsets)   // 按新偏移拷贝各列活行
    _segments = [segment]; _segmentCount = 1     // 填充完成后才发布
    _columnByteOffsets = segOffsets
    _entities = null; _data = null
    AssertConvertedInvariants(); AssertSegmentInvariants()
```

- 多段切分循环已删除（2026-11-30）：它只服务于"flat 超过一段"这一现已不可能的状态。剩余段由随后的 `GrowChunked(required - Capacity)` 追加。

- **旧 fast path 已删**：曾当 `_capacity == _segmentCapacity` 时将平坦数组直接当 segment[0] 零拷贝包装。统一到拷贝路径的理由：分段不变式一致执行、消除一个模式分支。
- 转换后状态：`_entities = null`，`_data = null`，`_segments` 填充，`AssertConvertedInvariants()` 在 DEBUG 下只验证 flat 字段已清空、`_segments` 非空；段容量等长与段覆盖 `_count` 由随后的 `AssertSegmentInvariants()` 验证（见下文"DEBUG 不变式断言"）。

### 3.2 GrowChunked（逐段扩容零拷贝）

分段后扩容只追加新段，不碰旧段数据。每段固定大小 `SegmentEntityCapacity`；段字节数每次调用只算一次。追加量按 `required - Capacity` 计算，所以晋升后不会多出一段空段。

### 3.3 跨段 swap-remove

和 flat 模式同一语义：把全局末行 `_count − 1` 移到被删行，再 `_count--`。末行可能在另一段，于是变成跨段拷贝。各段行数随 `_count` 自动推出（§3.6），不用逐段维护。

```csharp
Entity RemoveAt(int globalRow, EntityRecord[] records):
    lastRow = _count - 1
    if (globalRow != lastRow)
        // 两端都经 GetSegmentAndLocal 定位，可跨段
        CopySegmentColumn(srcSegIdx, srcLocalRow, destSegIdx, destLocalRow)
        records[moved.Id].RowIndex = globalRow   // RemoveAt 自己修被移动实体的行号
    _count--
    return moved   // 没有被移动实体时返回 default
```

- 2026-11-30 起 `RemoveAt` 拥有被移动 record 的行号修正（与 `CompactRemoveRows` 一致），调用方（Destroy、迁移）不再各自修正。被移动实体仍在同一原型，所以不改写 `record.Archetype`。

### 3.4 查询分段迭代

`Query` 的 `EnsureRefreshed()` 检测：
1. 全局 Archetype 数量变化 → `Refresh()` → `RebuildCache()`（**全量扫描 0..N**；archetype 现在按签名排序插入，不再支持 append-only 尾扫）
2. 已有匹配 Archetype 的 view shape 变化（chunked 增长 / 晋升）→ `RefreshViewsOnly()`，不重做匹配

分段后的 Archetype 在匹配时，每个 Segment 被包装为一个独立的 ChunkView。

### 3.5 GetEntityStorageUnsafe 平坦缓存（2026-06-21）

分段模式下 `GetEntityStorageUnsafe()` 原来每次调用 `new Entity[_count]` + 逐段 `Array.Copy`，在 `QueryEnumerator.MoveNext()` 热路径上造成每帧分配。

修复：引入 `_flatEntitiesGeneration` 计数器 + 缓存数组 `_cachedFlatEntities`。分段模式的实体布局变更（chunked `AllocateRows`/`RemoveAt`/`WriteEntityAt`/`GrowChunked` 等）时递增计数器——flat 模式下 `AllocateRows`/`WriteEntityAt` 提前返回，**不递增**；`GetEntityStorageUnsafe()` 仅在计数器与缓存版本不匹配时重建平坦数组，否则返回缓存引用——零分配零拷贝。

并行读契约要求首次/失效后的缓存构建也能安全发布。多个 reader 不得同时向共享 `_cachedFlatEntities` 边填充边发布 generation：后分配的空数组可能替换已填充数组，使另一个 reader 返回未完成内容。当前 miss 路径使用按需创建的私有同步对象串行重建，在锁内二次检查 generation，并以 `Volatile.Write` 最后发布 generation；hit 路径用 `Volatile.Read` 获取发布信号。同步对象只在 chunked cache 首次 miss 时分配，flat archetype 不增加对象分配。结构写仍严格禁止与 reader 并发。

### 3.6 段不变量：行号空间连续，段内行数由 `_count` 推出（2026-11-30 落地）

**结论**：活行恒占全局行号 `[0, _count)`，全局行 `r` 在段 `r >> shift`。所以段 `i` 的行数恒为 **`clamp(_count − i·segCap, 0, segCap)`**，由 `Archetype.GetSegmentCount(i)` 现算，`Segment` 不再存 `Count`。只有 `_count` 所在段可能不满，其后都是空段（`EnsureCapacity`/`GrowChunked` 预分配）。

- 曾经的错误强断言"除末段外所有段必须满"（commit `40165f7`，打破 20 个测试）和后来的弱断言"非空段连续在前"（2026-07-05）都围绕逐段 `Count` 字段。弱断言查不出 `seg0=5, seg1=3`（segCap=8）这类错位：`globalRow=5..7` 会落到 seg0 的死槽。字段删除后，这类状态无法表示。
- 随之变成 O(1)：`AllocateRows` 不再扫描"首个非满段"，直接 `row = _count; _count += n`；`Capacity` 不再逐段求和，而是 `_segmentCount · segCap`（夹到 `int.MaxValue`）；`CompactRemoveRowsChunked`/`ResetCount`/`RestorePackedBackup`/`ConvertToChunked`/`GrowChunked` 不再写段计数。
- 剩下的 DEBUG 不变量只有两条（见下方"DEBUG 不变式断言"）：每段容量等于 `segCap`；`_segmentCount · segCap ≥ _count`。
- 相关回归：`BUG_flat_entity_index_mismatches_global_row_when_segment_hole_exists`、`AllocateRows_skips_empty_tail_segments_and_fills_first_available`，以及 `RollbackState.Perf` 的 chunked peak 场景。

## 决策

- **单块模式零退化**：`!IsChunked`（flat 模式）时所有路径和原先完全一致（只多一个分支预测）
- **阈值按组件大小动态计算**：目标每段 2 MB，容量取 `RoundUpToPowerOf2(2MB / bytesPerEntity)` 再按 `ArrayMaxLength` 夹取（`MaxSegmentEntityCapacity` 夹取是死代码，2026-11-30 删除；无 16 下限；`bytesPerEntity == 0` 时为 65536）。2MB 的选择基于：超过 85000 字节的 `byte[]` 分配在 LOH（大对象堆），而 2MB 远高于此但仍是可控的单次分配。更小的段（如 256KB）会增加 segment 数量和遍历开销；更大的段则减少遍历开销但增加单次晋升分配的峰值内存。2MB 是经验平衡点。
- **行号映射用 shift/mask 而非除法或二分**：所有段**容量**等长（`Entities.Length == segCap`），且 segCap 是 2 的幂，`globalRow >> shift` / `globalRow & mask` 即可定位。段内行数由 `_count` 推出，只有 `_count` 所在段可能不满（§3.6）
- **`ChunkView.Count` 不缓存计数**：普通视图读 Archetype/segment 实时计数，切片视图读 `_rowCount`（`Slice()` 产生的子范围）。不要用字段缓存实体数，否则结构变更后会得到 stale count
- **不支持托管引用组件**：`flat byte[]` 不含 GC 跟踪，在 Archetype 构造时 fail fast
- **`AddEntity = AllocateRows(1) + WriteEntityAt`**：分配和写入分离设计。`AllocateRows` 负责扩容/模式切换后分配行号，`WriteEntityAt` 负责写入实体标识。每个方法独立读取 `IsChunked`，消除了老代码中 "EnsureCapacity 可能切换模式→调用方必须重检" 的 bug 类。代码位置：`Archetype.Storage.cs` 的 `AllocateRows` / `WriteEntityAt`
- **`ConvertToChunked` 统一拷贝路径**：旧 fast path（`_capacity == _segmentCapacity` 时零拷贝包装平坦数组）已删除。理由：分段 invariant（`Entities.Length == _segmentCapacity`、列偏移基于 `_segmentCapacity`）在所有路径一致执行，消除一个模式分支。
- **flat 以一段为上限（2026-11-30）**：chunk 布局经 `GetChunks`/`ForEachChunk` 可观察，lockstep 副本 Replay 一帧时必须看到 host Submit 时的同样 chunk；让晋升只看增长目标、ConvertToChunked 只出一段，是使"非空布局只取决于峰值行数"成立的最小改动。没有引入惰性分配，也没有改名 `chunkCapacity`（后者属于第二波）。
- **chunk 布局不变量只覆盖非空 chunk**：段从不回收，峰值后缩小的原型会保留空的尾部段（例 `[200, 0]`），而 Clone/Load 按活行数重建只得到 `[200]`。顺序 `ForEachChunk`/`GetChunks` 会看到这些空 view；并行分区跳过它们（`kb-parallel-query.md`）。需要按 chunk 产生副作用的系统不要依赖空 view 的个数。

## 认知模型

- 单块模式：Archetype = 1 个连续存储块 = 1 个 ChunkView
- 分段模式：Archetype = N 个 Segment = N 个 ChunkView
- EntityRecord 始终存全局行号，行号映射对 World 层完全透明

## 入口

- **核心逻辑**：`Archetype.Storage.cs` 的 `EnsureCapacity()` / `AddEntity()` / `RemoveAt()`
- **查询适配**：`QueryCache.cs` 的 `RebuildCache()` / `RefreshViewsOnly()` + `ChunkView.cs`
- **测试**：`ArchetypeTests.cs` 的 `Chunked_mode_*` 测试方法；容量/晋升回归 `ArchetypeCapacityTests.cs`；跨路径布局一致性 `ChunkLayoutParityTests.cs`

## Storage Invariants（集中参考）

> 以下不变量分散在多个 kb 页中，这里集中供存储层 refactor 时参考。
> 破环后会失败哪些测试见第三列。

| 不变量 | 描述 | 定义位置 | 相关测试 |
|--------|------|---------|---------|
| **Swap-remove 语义** | `RemoveAt(row, records)` 把最后一行移到被删行位置，并自己更新被移动实体的 `EntityRecord.RowIndex` | 本页 §3.3 + `kb-core-ecs.md` 坑点 | `ArchetypeTests`（fuzz 断言 `_records[moved.Id].RowIndex == removeIdx`）/ `WorldStructuralChangeTests` |
| **列偏移公式** | 元素定位 = `_columnByteOffsets[col] + row * _elementSizes[col]` | 本页 §2.5 与 `kb-core-ecs.md` 存储段 | 几乎所有读组件的测试（`ChunkTests`, `QueryTests`, `QueryFilterTests`） |
| **容量增长** | flat 恒 `_capacity <= segCap`（ctor 夹取）；翻倍目标 `max(required, 2·cap)` 超过 segCap 时晋升为一段，再 `GrowChunked(required - Capacity)` | 本页 §2.2 + §3.1 | `ArchetypeCapacityTests` / `ArchetypeTests` / `WorldLifecycleTests` |
| **非空 chunk 布局 = f(峰值行数)** | 逐行 Create、Submit、Replay、Clone、Load 对同一峰值行数得到相同的非空 chunk 行数序列；空尾段不在合同内 | 本页 架构结论 | `ChunkLayoutParityTests` / `ArchetypeCapacityTests.BUG_clone_and_load_keep_the_source_chunk_layout` |
| **晋升单向** | chunked 模式不回退为单块 | `kb-architecture-review.md` §2 | `ArchetypeTests.Chunked_mode_*` |
| **Padding 不参与 checksum** | 存储用 `GC.AllocateArray` 零初始化；v6 起 checksum 由字段级 codec 计算，显式忽略 padding/offset/pack，padding 内容变化不再改变 checksum | `kb-determinism-proof.md` §v5 字段 codec + `kb-snapshot-persistence.md` | `WorldSnapshotTests` (padding poison / checksum) / `FrameDeltaDeterminismTests` |
| **段容量等长 + 行号连续** | 所有段 `Entities.Length == SegmentEntityCapacity`（容量等长，2 的幂），`GetSegmentAndLocal` 用 shift/mask 定位。段内行数不存储，恒为 `clamp(_count − i·segCap, 0, segCap)` | 本页 §2.3 + §3.6 | `ArchetypeTests.Chunked_mode_*` / `AllocateRows_skips_empty_tail_segments_and_fills_first_available` |
| **`IsChunked` 重检（历史）** | 曾经的坑：`EnsureCapacity` 可能切换模式，老 API 返回后须重检 `_isChunked`。已解决：`AddEntity = AllocateRows(1) + WriteEntityAt`，每个方法内部单次读取 `IsChunked` | 本页 决策 + 坑点（历史） | `ArchetypeTests` / `CommandStreamTests` (materialize 路径) |
| **`_flatEntitiesGeneration` 失效与发布** | **分段模式下**布局变更（AllocateRows/WriteEntityAt/RemoveAt/GrowChunked/RestorePackedBackup/ResetCount）时递增；flat 模式提前返回、不递增（缓存不适用）。并行 reader 的重建串行化，完整填充后才发布 generation | 本页 §3.5 | `ChunkTests.GetEntities` / `QueryEnumerator` 热路径 / `BUG_parallel_first_chunked_entity_cache_read_publishes_complete_storage` |
| **RowIndex 全局性** | `EntityRecord.RowIndex` 始终是全局行号，模式透明 | 本页 认知模型 | `WorldStructuralChangeTests` / `IntegrationTests` |
| **Load 不能走 Add/Set/Remove** | 否则会挤压重排快照 chunk 边界 | `kb-snapshot-persistence.md` 决策 | `WorldSnapshotTests` (save+load round-trip) |

## 坑点

- **(已解决)** `EnsureCapacity` 可能在非分段路径中将 Archetype **切换为分段模式**，老的 `ReserveRows` 和 `AddEntity` 必须在 `EnsureCapacity` 返回后重新检查 `_isChunked`（2026-06-13 bugfix）。当前代码已重构为 `AddEntity = AllocateRows(1) + WriteEntityAt`，每个方法内部单次读取 `IsChunked`，消除了调用方二次重检的 bug 类。历史记录保留供参考。
- `ChunkView.Count` 不能用字段缓存实体计数：普通视图必须实时读取 Archetype/segment（结构变更后缓存会大于实际 span → IndexOutOfRangeException），切片视图读自己的 `_rowCount`
- `GetSegmentAndLocal` 假设所有段**容量**等长（`Entities.Length == SegmentEntityCapacity`），从而 `globalRow >> shift` / `globalRow & mask` 能定位段号。不要再给段加独立的行数字段：段内行数是 `_count` 的派生量（§3.6），独立字段会重新引入"字段与行号空间不一致"的错位类 bug

### DEBUG 不变式断言

- **`AssertSegmentInvariants()`**（`Archetype.Storage.cs`，`[Conditional("DEBUG")]`）：在 `AllocateRows`/`WriteEntityAt`/`RemoveAt`/`RestorePackedBackup` 等状态变更后调用。验证：① 每段 `Entities.Length == _segmentCapacity`（容量等长）；② `_segmentCount · _segmentCapacity ≥ _count`（段覆盖所有活行）。段内行数由公式推出，不再有可错位的逐段计数可查（§3.6）。
- **`AssertConvertedInvariants()`**（`Archetype.Storage.cs`，`[Conditional("DEBUG")]`）：在 `ConvertToChunked` 末尾调用。验证：`_entities is null`、`_data is null`、`_segments is not null`；段容量与覆盖由随后的 `AssertSegmentInvariants` 负责。
- **`AssertFlatCacheConsistent()`**（`Archetype.Storage.cs`，`[Conditional("DEBUG")]`）：在 `GetEntityStorageUnsafe` 返回前调用。验证：平坦缓存存在且 generation 匹配时，缓存数组长度 ≥ `_count`，并抽查前 32 行与 `GetEntity(i)` 一致。
