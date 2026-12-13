---
title: Cache & Memory Optimization Review
module: MiniArch.Core
description: Memory layout, cache behavior analysis, applied optimizations, and remaining opportunities for the ECS runtime
updated: 2026-12-13
---
# Cache & Memory Optimization Review

## 结论

MiniArch 的迭代热路径已经高度优化（pointer-bump、SoA、自适应 chunk 容量、无 bounds check），迭代本身几乎没有 cache 浪费。剩余优化空间集中在：**结构变更/批量创建少做小操作**、**实体随机访问减少 record cache miss**、**query 只在 chunk membership 变化时刷新快照**。

> 已删除子系统的优化记录（CommandBuffer 去重排序、TryGetArchetype 线性扫描、ResolveArchetypeForSpan 4 槽缓存等）已移除——相关代码于 2026-06-26 (CommandBuffer) 和 2026-06-29 (TryGetArchetype 死代码) 删除。历史可查 git log。

## 这个模块是干什么的

- 记录 ECS 热路径的 cache 局部性、已验证优化与剩余取舍；不充当性能基准的单一事实来源（门禁见 `kb-hero-pipeline-regression.md`）。

## 架构

- `World.Create.cs` 的每个泛型组件组合持有一个进程级整数 ID；每个 World 用自己的 `Archetype?[]` 按 ID 缓存原型。预热后两个 World 交替 `Create` 均不分配，静态侧不持有 World 引用。
- `RestoreState` 保留 archetype 对象和 Create 缓存；Load/Clone 从零容量 World 起步，只扩 snapshot slot 的 records/free list，不按总 slot 数预留批量 destroy scratch（`BUG_snapshot_load_and_clone_keep_destroy_scratch_lazy`）；`Dispose` 清理 World 的缓存数组。`CommandStream` 的物化计划（`_materializePlans`）跨 Submit 持有 `Archetype` 引用、没有失效标记：archetype 从不移除，计划在 World 生命周期内不会过期（2026-11-30 删除了永不变化的 generation 字段；2026-12-01 删除了 CommandStream 自己的 mask cache，见 `kb-command-stream.md`）。

## 决策

- 用每 World 直索引数组消除进程级单槽在多 World 间互相驱逐；全局 ID 仅作进程内缓存键，不进入 wire、排序或 checksum。高 ID 组合可能使只使用少量组合的 World 也扩容到该 ID，这是已知内存取舍。
- 不在 `RestoreState` 清缓存：回滚后 archetype 仍在 World 的 append-only 注册表中，清理反而会让稳态回滚重新分配。
- `OrderByEntityId()` 的排序缓存用 **fingerprint 形态**（`QueryCache.EntityIdSortCache`：以缓存数组长度 = 匹配实体数，加上每次枚举按 chunk 对匹配实体算的 salted SplitMix64 fingerprint 校验；未命中分配新数组，见 `kb-core-ecs.md`），而不是版本计数：`Archetype` 没有可作为 entity-set 版本的全量计数（曾经的 `_flatEntitiesGeneration` 只在 chunked 时递增，已随平坦实体缓存于 2026-11-30 删除）。`EntityIdSortCache.Count` 与 `SetEntityIdSortCache` 的 count 参数同日删除：长度就是计数。2026-07-09 的策略实验（harness 源码只在 `experiment/sort-cache-benchmark` 分支 `4522efa`，未合入 main）实测 VersionCache hit 3.3 ns vs FingerprintCache hit 176 µs@100K、fingerprint miss 比 NoCache 慢 10-18%，但它的 VersionCache 是**模拟**的（源码注释：`In real ECS this would be Archetype.EntitySetVersion`）——要兑现该结论必须先新增并维护完整 entity-set 版本计数（含 flat 模式、迁移、restore 路径）。若 `OrderByEntityId` 出现在真实 profile 里，再用该 harness 重新权衡。

## 内存布局总览

```
World (5 partial files — 详见 kb-architecture-review.md §10)
├── _records: EntityRecord[]   // 16B/entity: (Archetype ref, RowIndex, Version)
├── _archetypes: Dictionary<Signature, Archetype>
├── _archetypeByMask: Dictionary<ComponentMask, Archetype>  // canonical-only, Replay 零分配路径
├── _freeIds: int[]          // 有序 LIFO id；version 唯一保存在 _records
└── _createArchetypeCache: Archetype?[]      // 每 World 的泛型 Create 缓存

Archetype (3 partial files — 详见 kb-core-ecs.md)
├── _data: byte[]              // SoA packed, all columns in ONE array (non-chunked mode)
├── _segments: Segment[]       // chunked mode (promoted when capacity exceeds threshold)
├── _entities: Entity[]        // 8B/row, parallel to data (non-chunked)
├── _columnByteOffsets: int[]  // per-column byte offset into _data
├── _elementSizes: int[]       // per-column element size
├── _componentIdToColumnIndex: int[]  // component id → column index
├── _addDestinationCache: Archetype?[]      // 直索引，component id → 目标 archetype
└── _removeDestinationCache: Archetype?[]   // 直索引，component id → 目标 archetype
           ↓
ChunkView (public readonly struct view, 直接包裹 Archetype 或其 Segment)
```

## 热路径分析

| 路径 | 每帧频率 | Cache 行为 |
|------|----------|------------|
| 迭代 MoveNext (per row) | 数百万次 | ✅ Pointer bump，纯顺序 |
| chunk transition | 数千次 | ✅ 3-5 次数组查找，可忽略 |
| Entity Get/Set/Has | 取决于游戏逻辑 | ⚠️ `_records[id]` → 随机访问 |
| Entity Create/Destroy | 取决于游戏逻辑 | ⚠️ 2 数组 × 2-4 次随机访问 |
| Add/Remove component | 少见 | ⚠️ `Archetype.CopyRowAcrossEdge`（按“多出的一列”逐列拷贝，不再按类型查列） |
| Query invalidation check | 每查询每帧 1 次 | ✅ 快路径: archetypeCount int-compare；未变时再逐个已匹配 archetype 比较 `ChunkCount`（flat 是 1）。不是固定两次 int 比较，详见 `kb-query-invalidation.md` |

## 已应用的优化

### EntityRecord 合并（2026-06-03）

`World._versions` 和 `_locations` 合并为单个 `EntityRecord[] _records`：
```csharp
struct EntityRecord {
    Archetype? Archetype;  // 8 bytes (null = unoccupied)
    int RowIndex;          // 4 bytes: live row or free-stack index; undefined for reservations
    int Version;           // 4 bytes
}  // 16 bytes — 自然 8 字节对齐
```
减半 entity metadata 的 cache footprint。影响文件：World partial 文件族、`WorldSnapshot.cs`、`WorldClone.cs`、`EntityRecord.cs`。

### Edge Cache 直索引（2026-06-08）

`_addDestinationCache: Archetype?[]` / `_removeDestinationCache: Archetype?[]` 按 component ID 直索引。O(1) 查找，简单可靠。component ID 稀疏时数组可能膨胀，但当前场景组件 ID 紧凑，trade-off 合理。

> **单一事实来源**：edge cache 的完整 trade-off 分析在 `kb-architecture-review.md` §P2（已知问题）。

### CopySmall 2-byte fast path（2026-06-07）

`Archetype.Storage.cs` 的 `CopySmall` 增加 `case 2: Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<short>(ref src));`，覆盖最常见的小组件拷贝。

### 公共 API AggressiveInlining

`ChunkView.GetSpan<T>()`、`ChunkView.GetEntities()`、`Query.GetChunks()` 等公共薄转发方法必须加 `[MethodImpl(AggressiveInlining)]`。遗漏时 JIT 不内联，纯迭代场景退化 41%。

### SubmitAndSnapshotAsync 双缓冲池化（2026-06-22）

> **2026-11-30 起本节仅为历史**：`SubmitAndSnapshotAsync`/`SubmitAndSnapshotIntoAsync`、`FrozenState` 双缓冲与后台 worker 已删除，帧状态直接是 `CommandStream` 字段；权威 host 改用 `SnapshotInto` + `Submit`。删除理由与稳态对照见 `kb-command-stream.md`。

`SwapOutState()` 每帧分配 Dictionary/HashSet/数组的问题，通过**整体 FrozenState 双缓冲**解决：
- 后台 Task 完成后，整个 FrozenState（对象 + 所有内部数组 + Dictionary + HashSet）回收到 `_spareFrozen`
- 下一次 `SwapOutState` 直接交换 `_frozen` / `_spareFrozen` 两个 `FrozenState` 对象引用，旧 `_frozen` 作为只读快照交给 submit/build，spare 成为新的 recording state
- 闭包消除：`Task.Run(() => ...)` → 静态委托 `s_buildFromFrozen` + `Task.Factory.StartNew`
- **未消除的分配**（YAGNI 边界）：仅剩 `Task<FrameDelta>`（~80B，TAP 语义必需）和 `new FrameDelta()` 返回值

**重要：FrozenState 边界。** 录制数据应放进 `FrozenState`，这样 async 路径只需交换对象引用；仅录制期/重置期使用、不被后台 worker 读取的标量（如 cache/dirty flags）才直接留在 `CommandStream` 上，并必须在 `SwapOutState()` / `Clear()` 中重置。

**回归门禁数据**（2026-06-22，见 `kb-commandstream-game-perf.md`）：
- Movement-Stream: 1766 → 1818 rounds/s（+3%）
- Attack-Stream: 1045 → 1101 rounds/s（+5%）
- 内存稳定，无 GC Gen2 增长

> **注意**：这里的 Movement-Stream 1818 rounds/s 是 `SubmitAndSnapshotAsync` 路径的 2026-06-22 历史独立测量；当前 `HeroComing.Perf` 回归门禁的 `Submit` 路径 baseline 见 `kb-hero-pipeline-regression.md`（2026-07-06 为 Movement 2052.7 / Attack 1246.8）。两者是不同 harness，不要直接横向比较——详见 `kb-perf-harnesses.md`。

### CommandStream store cache / dirty flags（2026-07-05）

> 历史数据。当前录制不读 World，2026-12-13 移除两槽 LRU、store dirty 标记与按命令缓存的 Set 位置。直索引、单遍判活和实测见 `kb-command-stream.md`。

当时推进 Hero perf 时，保留了 4 个核心库内的低层微优化（详见 `kb-command-stream.md` “Hero perf CommandStream record/submit 微优化”）：

- `CommandStream.Set<T>` alive-first：mixed frame 中 existing Set 跳过 pending-batch probe。
- `GetOrCreateStore<T>()` 2-slot LRU cache：重复/交替组件类型少走 `Stores` 数组访问。
- `_hasStoreCommands` dirty flag：无命令 `Submit()` 少扫 store 表。
- `ComponentStore<T>.ApplyToWorld` hoist `Component<T>.ComponentType`。

**结论**：收益主要在 CommandStream record path；`existing-set` proxy 有明确改善，full HeroComing 单轮有较大噪声但门禁通过。不要把 no-promotion cache 当作已验证优化——该变体已因证据不足回退。

## 认知模型

把 MiniArch 的 cache 模型理解为 **"chunk 是 cache 友好的孤岛，entity lookup 是桥"**：
- chunk 内部：纯顺序访问，完美利用 prefetcher
- 跨 chunk：通过 archetype 的 segment 数组顺序跳转，可预测
- 跨 entity：`_records[id]` 是完全随机的，这是唯一不能被 prefetcher 帮助的地方

## 剩余优化机会

| 方向 | 状态 | 备注 |
|------|------|------|
| 列对齐 SIMD | **暂不做** | 热路径不用 SIMD；有需求时一行改 `_columnByteOffsets` 对齐 |
| `MoveNext` per-row 值拷贝 | **测量后决定** | C# struct 返回通常优化为寄存器传递 |
| 迁移拷贝顺序 | **已解决（2026-12-01）** | `CopyRowAcrossEdge` 按列号顺序拷贝；两侧列都按签名排序，单组件边上列号只差“跳过一列” |
| `EntityRecord` 压缩为无引用 metadata | **探索中** | 消除 8B Archetype 引用，但需间接寻址 |
| NativeMemory + 64B alignment | **高天花板** | 单独替换 `byte[]` 不保证收益 |
| ~~MigrationPlan 小优化~~ | **不存在** | 迁移拷贝已内联在 `Archetype.CopyRowAcrossEdge`，没有 MigrationPlan class |

## 坑点

- **持有 archetype 引用的缓存都没有失效机制，这是有意的**：archetype 永不移除，所以不需要 generation。将来若引入 archetype 回收，必须同时给 `World._createArchetypeCache`、edge cache 与 `CommandStream._materializePlans` 加失效（2026-11-30 已删除旧的 `_createArchetypeCacheGeneration`，它从不递增；CommandStream 的 mask cache 已于 2026-12-01 删除，计划未命中直接走 `World.GetOrCreateArchetype`）。
- **Edge cache 直索引**：按 componentId 直索引，component ID 稀疏时数组可能膨胀（见 `kb-architecture-review.md` §P2）
- **公共 API 薄转发必须加 `[AggressiveInlining]`**：遗漏会导致迭代退化 41%
- **`Archetype.ComputeColumnLayout` 列对齐**：当前每列起点按 `min(elementSize, 8)` 对齐（flat、每个 segment 与 packed backup 共用这份布局）；改为 64 会使每列浪费更多 padding（当前不做）

## 入口

- **看迭代热路径**：`Core/QueryCache.cs` 的 `EnsureRefreshed()` / `RebuildCache()` / `RefreshViewsOnly()`
- **看实体随机访问**：`World.cs` 的 `TryGetLocation()`、`World.StructuralChange.cs` 的 `MoveEntity()`（唯一的行迁移实现）
- **看 storage 布局**：`Archetype.Storage.cs` 的 `EnsureCapacity()`、`GetComponentRefAt<T>()`
- **看迁移拷贝**：`Archetype.Storage.cs` 的 `CopyRowAcrossEdge()`、`CopySmall()`
- **看 Create cache**：`World.Create.cs` 的 `CreateArchetypeCache<T...>.Id` / `GetCachedCreateArchetype()`；交替 World 零分配回归见 `MultiWorldCreateArchetypeCacheTests`
- **看 edge cache**：`Archetype.cs` 的 `_addDestinationCache` / `_removeDestinationCache`
