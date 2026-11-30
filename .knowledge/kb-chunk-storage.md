---
title: Chunk 存储
module: MiniArch.Core
description: Archetype 存储架构 — 一种 chunk 表示（flat 存储即 chunk 0，超过一段零拷贝晋升为分段），SoA 布局、按存储块写一次的冷路径、跨段 swap-remove、chunk 布局一致性、按 chunk 读取
updated: 2026-11-30
---
# Chunk 存储

## 这个模块是干什么的

- `Archetype` 直持全部存储（`_data: byte[]`、`_entities: Entity[]`、列偏移、元素大小、`Segment[]`），存储操作在 `Archetype.Storage.cs` partial 文件中
- 存储只有**一种 chunk 表示**：分段模式下每个 Segment 是一个 chunk；flat（单块）模式下 flat 数组就是 chunk 0
- `ChunkView`（public readonly struct）是一个 chunk 的只读视图，保存的 chunk index 恒 `>= 0`
- 这个模块不负责：Query 匹配与失效（见 `kb-query-invalidation.md`）、并行分区（见 `kb-parallel-query.md`）、回滚 payload 的池化与 lease（见 `kb-snapshot-persistence.md`）

## 架构

**结论（2026-11-30）**：

1. flat 存储恒不超过一段（`_capacity <= _segmentCapacity`），所以全局行 `r` 在两种模式下都位于 chunk `r >> shift` 的局部行 `r & mask`；flat 的每一行映射到 `(0, r)`。读路径不需要区分模式，只问 `ChunkCount` / `GetChunk*`。
2. flat 超过一段时**零拷贝晋升**：flat 先长到恰好一段（一次普通 `GrowFlat`），其布局就是段布局，然后直接成为 segment 0（`PromoteToChunked`），没有一行被拷两次。
3. **非空 chunk 的行数序列只取决于当前行数（`EntityCount`）与段容量**：`GetChunkRowCount(i) = clamp(_count − i·segCap, 0, segCap)`，而 flat 恒不超过一段，所以同一行数在两种存储模式下得到同一序列，与行是逐行创建、Submit、Replay、Clone 还是 Load 分配无关，也与历史峰值无关（`ChunkLayoutParityTests` 钉住）。只有 `ChunkCount`（空的尾部段个数）取决于峰值/历史：段不回收，这些空段不属于这条不变量；并行分区跳过它们。
4. chunked 平坦实体缓存（`_cachedFlatEntities` + generation + 锁）已删除；所有读者按 chunk 读（§3.5）。

### 2.1 两种存储形态，一种 chunk 视角

**flat（单块）**（默认）：
```
  _entities: Entity[]          // 长度 = _capacity
  _data: byte[]                // ComputeColumnLayout(_elementSizes, _capacity)
  容量: 构造时 min(capacity, segCap)；翻倍，目标超过 segCap 即晋升
  ChunkCount = 1，chunk 0 = (_entities, _data)
```

**分段**（晋升后，单向不回退）：
```
  _segments: Segment[]         // Segment { Entities, Data }，不存行数
  _segmentCount
  ChunkCount = _segmentCount，chunk i = _segments[i]
```

chunk 访问（internal，`Archetype.Storage.cs`）：

| 成员 | 含义 |
|---|---|
| `ChunkCount` | 分段时为段数，flat 时为 1 |
| `GetChunk(i)` | 返回该 chunk 的 `Segment`（flat 时把 flat 数组包成 chunk 0） |
| `GetChunkRowCount(i)` | `clamp(_count − (i << shift), 0, segCap)`，两种模式同一公式 |
| `GetChunkEntities(i)` / `GetChunkComponentSpan<T>(i, col)` | 该 chunk 的活行实体 / 列 span |

### 2.2 阈值

```csharp
// 每段目标 2 MB，实体数根据组件大小动态计算（Archetype.ComputeSegmentEntityCapacityForSize）
const int TargetSegmentBytes = 2 * 1024 * 1024;
var target = BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, TargetSegmentBytes / perEntityBytes));
var safeByArray = 1u << BitOperations.Log2((uint)(Array.MaxLength / perEntityBytes));
SegmentEntityCapacity = checked((int)Math.Min(target, safeByArray));
// perEntityBytes == 0 → 65536；容量总是 2 的幂，没有 16 下限；target 至多 2^21 行，无需额外上限
// 例：Position (8 bytes) → 262144 entities/segment；Position+Velocity (16 bytes) → 131072 entities/segment
```

**容量与晋升规则**（`Archetype` ctor + `EnsureCapacity`）：

```csharp
ctor:          _capacity = Math.Min(capacity, segCap)   // World 的 initialArchetypeCapacity 只是初始提示，夹到一段
EnsureCapacity(required):
    if (!IsChunked)
        newCap = Math.Max(required, _capacity * 2)
        if (newCap <= segCap) { GrowFlat(newCap); return; }
        PromoteToChunked()                               // 零拷贝，见 §3.1
    GrowChunked(required - Capacity)                     // 只追加需要的段
```

- `World(int initialArchetypeCapacity = 128, int entityCapacity = 64)`：第一个参数是每个新原型预分配的行数（2026-11-30 由 `chunkCapacity` 改名，名字诚实：chunk 大小由组件大小决定，不由它决定）。上限 `World.MaxInitialArchetypeCapacity`（2^20），World 构造与 Snapshot Load 共用；v5 header 里这个 int32 字段的位置和字节不变。
- 修复前（S1/C1，2026-11-30 wave 1）：ctor 按该参数直接分配，批量 `EnsureCapacity(n)` 能把 flat 长到超过一段，之后一次切出多段，同样行数在不同路径上得到不同 chunk 划分（例：逐行 `[256, 45]` vs 批量 `[301]`）。回归见 `kb-code-review-findings.md` 2026-11-30 条。
- 组件类型只在构造时校验一次（`ComputeElementSizes` → `_elementSizes`），增长路径不再重复校验或分配临时 `int[]`。

### 2.3 行号映射

- `GetChunkAndLocal(globalRow) = (globalRow >> _segmentBitShift, globalRow & _segmentMask)`，两种模式通用（flat 行恒 `< segCap`，所以落在 chunk 0）。段容量是 2 的幂，用 shift/mask，不是除法
- 单 cell 热路径（`GetColumnRef`、`GetEntity`、`WriteEntityAt`）仍先判 `IsChunked`：flat 分支直接按行索引，省掉一次 shift/mask
- `EntityRecord.RowIndex` 始终存全局行号，不变

### 2.4 存储相关文件

- `Archetype.cs`：字段、`Segment` 内部结构体、段容量计算
- `Archetype.Storage.cs`：chunk 访问、增长与晋升、行分配与删除、组件读写、行拷贝、packed backup、列布局
- `ChunkView.cs`：public readonly struct，一个 chunk（或其切片）的视图
- `Core/QueryCache.cs`：每个匹配原型的每个 chunk 产生一个 ChunkView

### 2.5 ChunkView

```csharp
// 简化示意；真实实现含切片重载与 DEBUG 断言，见 ChunkView.cs
internal ChunkView(Archetype archetype, int chunkIndex)        // chunkIndex 恒 >= 0
public int Count => _rowCount >= 0 ? _rowCount : _archetype.GetChunkRowCount(_chunkIndex);
public Span<T> GetSpan<T>()                                    // Release 不检查 T 是否存在
    => SpanAt<T>(_archetype.GetComponentIndexFast(Component<T>.ComponentType));
public bool TryGetSpan<T>(out Span<T> span)                    // 可选组件：缺 T 时返回 false + 空 span
private Span<T> SpanAt<T>(int col)
{
    var full = _archetype.GetChunkComponentSpan<T>(_chunkIndex, col);
    return _rowCount >= 0 ? full.Slice(_startRow, _rowCount) : full;
}
```

- `GetSpan<T>` 在 Release 下两种模式都不检查：chunk 的原型缺 `T` 时抛 `IndexOutOfRangeException`（2026-11-30 前 flat 原型抛 `ArgumentException`）；Debug 先断言并提示用 `TryGetSpan`。钉住：`ChunkColumnIndexTests.GetSpan_of_a_missing_component_throws_IndexOutOfRange_in_both_storage_modes`（`#if !DEBUG`）。
- `TryGetSpan<T>(out Span<T>)` 取代了旧的公开 `TryGetComponentIndex<T>` + `UnsafeGetComponentSpanAt<T>(index)` 组合：同一件事（可选组件取列）只留一个公开入口，且不再允许把一个原型的列号用到另一个原型上。`GetSpan`/`TryGetSpan` 共用私有 `SpanAt<T>`。
- flat 原型晋升后，指向 chunk 0 的旧 view 仍然有效（flat 数组就是 segment 0），所以 Query 只在原型的 `ChunkCount` 变化时重建 view（`kb-query-invalidation.md`）。

## 分段存储细节

### 3.1 PromoteToChunked（零拷贝晋升）

当 flat 的增长目标 `max(required, 2·_capacity)` 超过 `SegmentEntityCapacity` 时由 `EnsureCapacity` 调用：

```csharp
PromoteToChunked():
    if (_capacity < _segmentCapacity)
        GrowFlat(_segmentCapacity)          // 普通 flat 增长：flat 数组长到恰好一段，布局 = 段布局
    _segments = [new Segment { Entities = _entities, Data = _data }]
    _segmentCount = 1
    _entities = null; _data = null
    AssertSegmentInvariants()
```

- **推翻旧决策**：2026-11-30 前 `ConvertToChunked` 总是新建一段并把 flat 活行拷进去（"统一拷贝路径"，曾删除 `_capacity == _segmentCapacity` 时的零拷贝包装）。理由当时是"分段不变式一致执行、少一个模式分支"。现在 flat 恒不超过一段、`ComputeColumnLayout(_, segCap)` 就是段布局，包装 flat 数组不再需要任何特例，反而省掉一次全量拷贝；段不变式由 `AssertSegmentInvariants` 照常检查。
- 代价：晋升前 flat 先分配到整段大小（峰值内存一次 `segCap` 行的块）。之后剩余段由 `GrowChunked(required - Capacity)` 追加。
- `ConvertToChunked`、`AssertConvertedInvariants`、多段切分循环均已删除。

### 3.2 GrowChunked（逐段扩容零拷贝）

分段后扩容只追加新段，不碰旧段数据。每段固定大小 `SegmentEntityCapacity`；段字节数（最后一列偏移 + 最后一列宽 × segCap）每次调用只算一次。追加量按 `required - Capacity` 计算，所以晋升后不会多出一段空段。

### 3.3 冷路径按存储块写一次；`RemoveAt` 保留两半

拷贝原语（`Archetype.Storage.cs` "Row copies" 段）：

| 原语 | 做什么 | 调用方 |
|---|---|---|
| `CopyRows(src, srcOffsets, srcRow, dst, dstOffsets, dstRow, rows)` | 在两个存储块之间拷连续行（实体 + 全部列，各自的列偏移）；块 = chunk 或 packed backup | `GrowFlat`、`CopyRowsFrom`、`CopyToPackedBackup`、`RestorePackedBackup` |
| `CopyRowsFrom(source)` | 把同签名原型的全部活行追加到本空原型（取代 `CopyColumnsFrom` 与 Clone 里逐行的实体修正）；非空目标抛 `InvalidOperationException` | `WorldClone` |
| `CopyRow(src, dst)` | 一行的全部列（不碰实体列；取代 `CopyRemovedRow`/`CopySegmentColumn`） | `CompactRemoveRows`、`World.Clone(Entity)`（同原型克隆不再有 `ReferenceEquals` 特例） |
| `CopyRowData` / `GetColumnRef` | 两个 chunk 数据数组间拷一行 / 单 cell 引用 | `RemoveAt`、`CopyRow` / `CopyComponent`、`GetComponentRefAt`（传 `Unsafe.SizeOf<T>()`）、raw 读写、`GetWritableComponentBytes` |

跨段 swap-remove 和 flat 同一语义：把全局末行 `_count − 1` 移到被删行，再 `_count--`；末行可能在另一段。

```csharp
Entity RemoveAt(int row, EntityRecord[] records):
    if (!IsChunked) { ...flat 半边：_entities/_data 直接索引... }
    else            { ...chunked 半边：两端都经 GetChunkAndLocal，可跨段... }
    // 两半都：CopyRowData(last → row)；records[moved.Id].RowIndex = row；清末行实体槽
    _count--
    return moved   // 没有被移动实体时返回 default
```

- `RemoveAt` **刻意不统一**：它是 Destroy/Remove 的结构热路径，热路径规则不许为统一形式加分支或 shift/mask（见 `kb-code-review-findings.md` 非 bug 表）。`CompactRemoveRows`、行拷贝与 cell 引用已统一。
- `RemoveAt` 拥有被移动 record 的行号修正（与 `CompactRemoveRows` 一致），调用方（Destroy、迁移）不再各自修正。被移动实体仍在同一原型，所以不改写 `record.Archetype`。
- `CompactRemoveRows`（密集批量删除）是一条循环：每个被填的洞 `GetEntity(tail)` → `WriteEntityAt(row)` → `CopyRow(tail, row)` → 修 `RowIndex`；死实体槽按 chunk 用 `Array.Clear` 清零。chunked 下"末 chunk 的行填进 chunk 0 的洞"由 `ChunkedRowMoveTests.Dense_multi_segment_batch_destroy_fills_chunk0_holes_from_the_last_chunk` 覆盖；跨 chunk 的 `CopyRow` 在 `World.Clone(Entity)` 触发晋升时由 `Clone_of_a_chunk0_entity_that_promotes_storage_copies_every_column` 覆盖。`World.Destroy(ReadOnlySpan<Entity>)` 对 ≤ 8 个 handle（`SmallDestroyThreshold`）走逐个 `Destroy`，到不了这里（`kb-test-workflow.md` 坑点）。

### 3.4 查询按 chunk 迭代

`QueryCache.EnsureRefreshed()` 检测：
1. 全局 Archetype 数量变化 → `Refresh()` → `RebuildCache()`（**全量扫描 0..N**；archetype 按签名排序插入，不支持 append-only 尾扫），随后 `RebuildChunkViews()`
2. 已有匹配 Archetype 的 `ChunkCount` 变化（追加了段）→ `RefreshViewsOnly()`，不重做匹配

每个匹配原型的每个 chunk 被包装为一个独立的 ChunkView。flat→chunked 晋升不改变 `ChunkCount`（都是 1），view 也不需要重建（§2.5）。

### 3.5 按 chunk 读取（平坦实体缓存已删除，2026-11-30）

**结论**：存储不再维护"把各段实体拼成一个数组"的派生状态。需要遍历全部实体的读者直接按 chunk 读：

- `QueryEnumerator`：`MoveNext` 在当前 chunk 内递增，越界时 `MoveNextChunk` 跳到下一个非空 chunk（跨原型）；遇到空 chunk 即认为该原型已无行（行按 chunk 从前往后填）
- `OrderByEntityId`：fingerprint 与未命中时的物化都按 chunk 读；`OrderByComponent`：按 chunk 把 `(值, Entity)` 读进 pooled buffer
- `World.Destroy(in QueryDescription)`：按 chunk `KillEntityRecords(GetChunkEntities(chunk))` 后 `ResetCount()`
- `WorldClone`：`CopyRowsFrom` 一次拷一个 chunk；`WorldValidator`：`GetEntity(row)`
- 测试侧需要"全部实体"的地方用 `tests/MiniArch.Tests/Core/TestSupport/ArchetypeTestExtensions.GetEntities`（拷贝出来，不进生产代码）

历史：2026-06-21 为消除 `QueryEnumerator` 每帧 `new Entity[_count]` 引入 `_cachedFlatEntities` + `_flatEntitiesGeneration`（只在 chunked 时递增）；2026-07 又为并行首读加了私有锁与 volatile 发布（`BUG_parallel_first_chunked_entity_cache_read_publishes_complete_storage`）。按 chunk 读之后这些都不需要：4 个字段、generation、锁、所有失效点与 `GetEntityStorageUnsafe`/`Archetype.GetEntities` 一并删除。并行只读者现在直接读存储数组，没有需要发布的共享状态（`ArchetypeTests.Parallel_readers_see_complete_chunked_entity_storage`）。删除前的测量见 `kb-design-rationale.md` §4；改后的性能 A/B 由主会话补录。

### 3.6 段不变量：行号空间连续，chunk 行数由 `_count` 推出

**结论**：活行恒占全局行号 `[0, _count)`，全局行 `r` 在 chunk `r >> shift`。所以 chunk `i` 的行数恒为 **`clamp(_count − i·segCap, 0, segCap)`**，由 `Archetype.GetChunkRowCount(i)` 现算（flat 是 i = 0 的特例），`Segment` 不存 `Count`。只有 `_count` 所在 chunk 可能不满，其后都是空段（`EnsureCapacity`/`GrowChunked` 预分配）。

- 曾经的错误强断言"除末段外所有段必须满"（commit `40165f7`，打破 20 个测试）和后来的弱断言"非空段连续在前"（2026-07-05）都围绕逐段 `Count` 字段。弱断言查不出 `seg0=5, seg1=3`（segCap=8）这类错位：`globalRow=5..7` 会落到 seg0 的死槽。字段删除后，这类状态无法表示。
- 随之变成 O(1)：`AllocateRows` 直接 `row = _count; _count += n`；`Capacity` 是 `_segmentCount · segCap`（夹到 `int.MaxValue`）；`CompactRemoveRows`/`ResetCount`/`RestorePackedBackup`/`PromoteToChunked`/`GrowChunked` 不写段计数。
- 剩下的 DEBUG 不变量只有两条（见下方"DEBUG 不变式断言"）：每段容量等于 `segCap`；`_segmentCount · segCap ≥ _count`。
- 相关回归：`BUG_flat_entity_index_mismatches_global_row_when_segment_hole_exists`、`AllocateRows_skips_empty_tail_segments_and_fills_first_available`，以及 `RollbackState.Perf` 的 chunked peak 场景。

### 3.7 Packed backup 是一个 Count 行的 chunk

`ComputeColumnLayout(elementSizes, rows, offsets)` 是唯一的对齐列布局（每列起点按 `min(elementSize, 8)` 对齐）：flat 按其容量、段按 segCap、packed backup 按活行数都用它。所以回滚 backup 就是一个 `Count` 行的 chunk：`CopyToPackedBackup` / `RestorePackedBackup` 逐 chunk 调 `CopyRows`（backup 侧行偏移 `chunk << shift`）；restore 用当前存储布局，晋升前捕获的 backup 能恢复进已晋升的原型。

## 决策

- **一种 chunk 表示**：flat 是 chunk 0，冷路径与读路径都只问 `ChunkCount`/`GetChunk*`，不再有 `NonChunkedSegmentIndex(-1)` / `NonChunkedShape` 这类"flat 特殊值"。热路径（`RemoveAt`、单 cell 访问）保留 `IsChunked` 分支，因为统一形式要多做 shift/mask
- **阈值按组件大小动态计算**：目标每段 2 MB，容量取 `RoundUpToPowerOf2(2MB / bytesPerEntity)` 再按 `Array.MaxLength` 夹取（无 16 下限；`bytesPerEntity == 0` 时为 65536；旧 `ArrayMaxLength` 常量已换成 BCL `Array.MaxLength`）。2MB 的选择基于：超过 85000 字节的 `byte[]` 分配在 LOH，而 2MB 远高于此但仍是可控的单次分配。更小的段会增加 segment 数量和遍历开销；更大的段则增加单次分配的峰值内存。2MB 是经验平衡点
- **行号映射用 shift/mask 而非除法或二分**：所有段**容量**等长（`Entities.Length == segCap`），且 segCap 是 2 的幂；chunk 行数由 `_count` 推出（§3.6）
- **`ChunkView.Count` 不缓存计数**：普通视图读 `GetChunkRowCount` 实时计数，切片视图读 `_rowCount`（`Slice()` 产生的子范围）。不要用字段缓存实体数，否则结构变更后会得到 stale count
- **不支持托管引用组件**：`flat byte[]` 不含 GC 跟踪，在 Archetype 构造时 fail fast（含任意深度的 `LayoutKind.Auto` 字段）
- **`AddEntity = AllocateRows(1) + WriteEntityAt`**：分配和写入分离。`AllocateRows` 负责扩容/模式切换后分配行号，`WriteEntityAt` 负责写入实体标识，各自独立读取 `IsChunked`，消除了"EnsureCapacity 可能切换模式→调用方必须重检"的 bug 类
- **零拷贝晋升**（2026-11-30，推翻"统一拷贝路径"）：见 §3.1
- **flat 以一段为上限（2026-11-30 wave 1）**：chunk 布局经 `GetChunks`/`ForEachChunk` 可观察，lockstep 副本 Replay 一帧时必须看到 host Submit 时的同样 chunk；让晋升只看增长目标、晋升只出一段（flat 因此恒不超过一段），是使"非空 chunk 行数序列只取决于当前行数与段容量"成立的最小改动。没有引入惰性分配
- **chunk 布局不变量只覆盖非空 chunk**：段从不回收，峰值后缩小的原型会保留空的尾部段（例 `[200, 0]`），而 Clone/Load 按活行数重建只得到 `[200]`。顺序 `ForEachChunk`/`GetChunks` 会看到这些空 view；并行分区跳过它们（`kb-parallel-query.md`）。需要按 chunk 产生副作用的系统不要依赖空 view 的个数

## 认知模型

- 一个原型 = `ChunkCount` 个 chunk；chunk 0 在 flat 时是 flat 数组、晋升后是 segment 0（同一对数组）
- `ChunkView` = (原型, chunk index ≥ 0, 可选切片)；一个 chunk 一个 view
- EntityRecord 始终存全局行号，行号映射对 World 层完全透明

## 入口

- **核心逻辑**：`Archetype.Storage.cs` 的 `EnsureCapacity()` / `PromoteToChunked()` / `AllocateRows()` / `RemoveAt()` / `CompactRemoveRows()` / `CopyRows()`
- **查询适配**：`QueryCache.cs` 的 `RebuildCache()` / `RebuildChunkViews()` / `RefreshViewsOnly()` + `ChunkView.cs`
- **测试**：`ArchetypeTests.cs`（`Chunked_mode_*`、`CopyRowsFrom_*`、并行读者）；容量/晋升回归 `ArchetypeCapacityTests.cs`；跨路径布局一致性 `ChunkLayoutParityTests.cs`；`GetSpan`/列索引 `ChunkColumnIndexTests.cs`；chunked 跨 chunk 行移动（dense 批量删除、晋升中的单实体 Clone）`ChunkedRowMoveTests.cs`

## Storage Invariants（集中参考）

> 以下不变量分散在多个 kb 页中，这里集中供存储层 refactor 时参考。
> 破环后会失败哪些测试见第四列。

| 不变量 | 描述 | 定义位置 | 相关测试 |
|--------|------|---------|---------|
| **Swap-remove 语义** | `RemoveAt(row, records)` 把最后一行移到被删行位置，并自己更新被移动实体的 `EntityRecord.RowIndex` | 本页 §3.3 + `kb-core-ecs.md` 坑点 | `ArchetypeTests`（fuzz 断言 `_records[moved.Id].RowIndex == removeIdx`）/ `WorldStructuralChangeTests` |
| **列偏移公式** | 元素定位 = `_columnByteOffsets[col] + localRow * _elementSizes[col]`；布局由唯一的 `ComputeColumnLayout` 给出 | 本页 §2.5、§3.7 与 `kb-core-ecs.md` 存储段 | 几乎所有读组件的测试（`ChunkTests`, `QueryTests`, `QueryFilterTests`） |
| **容量增长** | flat 恒 `_capacity <= segCap`（ctor 夹取）；翻倍目标 `max(required, 2·cap)` 超过 segCap 时零拷贝晋升为一段，再 `GrowChunked(required - Capacity)` | 本页 §2.2 + §3.1 | `ArchetypeCapacityTests` / `ArchetypeTests` / `WorldLifecycleTests` |
| **flat = chunk 0** | flat 行 `r < segCap`，`GetChunkAndLocal(r) = (0, r)`；`GetChunkRowCount(0)` 在 flat 时等于 `_count` | 本页 架构结论 + §2.3 | `ChunkColumnIndexTests` / `ArchetypeTests` |
| **非空 chunk 布局 = f(当前行数, segCap)** | 非空 chunk 行数序列由 `GetChunkRowCount` 从当前 `_count` 现算，与历史峰值无关；逐行 Create、Submit、Replay、Clone、Load 对同一行数得到同一序列。`ChunkCount`（空尾段个数）取决于峰值/历史，不在合同内 | 本页 架构结论 | `ChunkLayoutParityTests`（含缩小后的 `Shrunk_source_and_its_clone_load_and_rollback_share_one_non_empty_layout`：峰值 600、现 300 行，源/Clone/Load 都是 `[256, 44]`，源仍有 3 个 view） / `ArchetypeCapacityTests.BUG_clone_and_load_keep_the_source_chunk_layout` |
| **晋升单向** | chunked 模式不回退为单块 | `kb-architecture-review.md` §2 | `ArchetypeTests.Chunked_mode_*` |
| **Padding 不参与 checksum** | 存储用 `GC.AllocateArray` 零初始化；checksum 由字段级 codec 计算，显式忽略 padding/offset/pack | `kb-determinism-proof.md` §v5 字段 codec + `kb-snapshot-persistence.md` | `WorldSnapshotTests` (padding poison / checksum) / `FrameDeltaDeterminismTests` |
| **段容量等长 + 行号连续** | 所有段 `Entities.Length == SegmentEntityCapacity`（容量等长，2 的幂），`GetChunkAndLocal` 用 shift/mask 定位。chunk 行数不存储，恒为 `clamp(_count − i·segCap, 0, segCap)` | 本页 §2.3 + §3.6 | `ArchetypeTests.Chunked_mode_*` / `AllocateRows_skips_empty_tail_segments_and_fills_first_available` |
| **`IsChunked` 重检（历史）** | 曾经的坑：`EnsureCapacity` 可能切换模式，老 API 返回后须重检 `_isChunked`。已解决：`AddEntity = AllocateRows(1) + WriteEntityAt`，每个方法内部单次读取 `IsChunked` | 本页 决策 | `ArchetypeTests` / `CommandStreamTests` (materialize 路径) |
| **RowIndex 全局性** | `EntityRecord.RowIndex` 始终是全局行号，模式透明 | 本页 认知模型 | `WorldStructuralChangeTests`（`IntegrationTests` 2026-11-30 起只走公共 API，不再守这一条） |
| **Load 不能走 Add/Set/Remove** | 否则会挤压重排快照 chunk 边界 | `kb-snapshot-persistence.md` 决策 | `WorldSnapshotTests` (save+load round-trip) |

## 坑点

- **(已解决)** `EnsureCapacity` 可能在非分段路径中将 Archetype **切换为分段模式**，老的 `ReserveRows` 和 `AddEntity` 必须在 `EnsureCapacity` 返回后重新检查 `_isChunked`（2026-06-13 bugfix）。当前 `AddEntity = AllocateRows(1) + WriteEntityAt` 已消除这类 bug。
- `ChunkView.Count` 不能用字段缓存实体计数：普通视图必须实时读取（结构变更后缓存会大于实际 span → `IndexOutOfRangeException`），切片视图读自己的 `_rowCount`
- `GetChunkAndLocal` 假设所有段**容量**等长、flat 不超过一段。不要再给段加独立的行数字段（行数是 `_count` 的派生量，§3.6），也不要让 flat 长过一段（chunk 0 的映射会失效）
- 不要重新引入"全部实体的平坦数组"缓存：读者按 chunk 读即可，缓存需要失效点与并行发布锁（§3.5）
- `ChunkView.GetSpan<T>` 在 Release 不检查 `T` 是否在该 chunk 的原型里；可选组件用 `TryGetSpan<T>`

### DEBUG 不变式断言

- **`AssertSegmentInvariants()`**（`Archetype.Storage.cs`，`[Conditional("DEBUG")]`）：在 `PromoteToChunked`/`AllocateRows`/`RemoveAt`/`CompactRemoveRows`/`RestorePackedBackup` 后调用。验证：① 每段 `Entities.Length == _segmentCapacity`（容量等长）；② `_segmentCount · _segmentCapacity ≥ _count`（段覆盖所有活行）。flat 时直接返回。
- **`ChunkView.AssertValid()`**（`[Conditional("DEBUG")]`）：构造 view 时验证 chunk index 在 `[0, ChunkCount)` 内。
- 已删除：`AssertConvertedInvariants`（随 `ConvertToChunked`）、`AssertFlatCacheConsistent`（随平坦实体缓存）。
