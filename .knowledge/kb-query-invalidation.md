---
title: Query Invalidation System
module: MiniArch.Core Query
description: Constant-time hot check via world archetype count and physical segment appends; sorted rematch or view-only refresh
updated: 2026-12-13
---
# Query Invalidation System

## 这个模块是干什么的

- 检测 Query 匹配的 archetype 集合是否发生变化
- 决定何时刷新 Query 的快照（archetype + chunk view 列表）
- 热路径 O(1)；新原型全量匹配，已有原型追加段时按需只重建 views

## 架构

### World 内的查询复用

- `World._queries` 是唯一的 `Dictionary<QueryDescription, QueryCache>`；`GetOrCreateQueryCache`（2026-11-30 前叫 `GetAdvancedQuery`）命中时直接返回已有 cache，miss 时才编译 `QueryFilter` 并构造 `QueryCache`。生产代码只经这个方法构造 `QueryCache`（静态工厂 `QueryCache.Create` 与 `MatchedArchetypes` 属性已删除；测试与 profiling runner 直接 `new QueryCache(world, filter)` 或调用这个方法）。
- 描述中的 Required/Excluded/Any 是不可变、去重且规范排序的 Type 集合，Exact 参与值相等；同一 World 的等价描述共享同一 cache，不同 World 不共享（`QueryFilterTests.Equal_complex_descriptions_share_one_cached_query` 用 `Assert.Same` 钉住）。这三个集合只有 internal 的 `GetRequiredTypes()`/`GetExcludedTypes()`/`GetAnyTypes()` span 访问器；公开的 `RequiredTypes`/`ExcludedTypes`/`AnyTypes` 与 `IsExact` 已于 2026-11-30 删除/改 internal。`QueryComponentSet` 只是 filter 内的排序组件数组，不参与相等比较（其 `IEquatable`/`Equals`/`GetHashCode` 已删除）。
- 首次 materialize 用 `Volatile.Read` + 字典 copy-on-write + CAS 发布，竞争失败者重新查当前表；已发布字典在正常查询期间不原地修改。Dispose 清理这张表；`InitializeSnapshotSlots` 仍拒绝已有 query cache 的 World。
- `QueryFilter` 仍是 cache 的匹配数据，不是另一张独立缓存。2026-10-12 删除了旧 `Description → Filter → Cache` 两级查表及第二套发布循环；公共 Query API、匹配和失效语义不变。

### QueryCache 内的结果失效

`GetArchetypeSpan`、`GetArchetypeArray`、`GetChunkViewSpan` 都先经 `EnsureRefreshed()`。Debug 先 `AssertNoStructChange()`。热路径比较 `World.ArchetypeCount` 和 `World.SegmentAppends.Count` 与 `Volatile.Read` 的 `_lastArchetypeCount`、`_lastGrowth`；一致就返回，不逐个检查匹配原型。

发生变化才进 `Refresh()`，锁内 double-check：

1. 原型数变（含首次）：`PublishArchetypeSnapshot` 按稳定组件身份集合排序插入，`RebuildCache()` 全量匹配两遍（计数、填充并清尾），再重建 views。
2. 仅发生物理追加：对已匹配原型求 `ChunkCount` 总和。段只增不减，和等于 `_chunkViewCount` 就证明追加在查询之外，不分配、不重建、不增 `RefreshCount`。否则只重建 views，不重做匹配。
3. `RebuildChunkViews` 按原型、chunk 顺序填充，每个物理 chunk 一个 view（含空段）。快照就绪后才 `Volatile.Write` 发布 `_lastGrowth` 再 `_lastArchetypeCount`。

## 决策

- **描述直接缓存 QueryCache**：所有查询入口都已有 `QueryDescription`，其规范化与值相等足以复用 cache；不再为中间 filter 单独保存一张 COW 表。Filter 留在 cache 中承担匹配，不引入新公共抽象。
- **数量变化时全量重建**：archetype 对象不会因普通销毁被移除，但有序 snapshot 的新条目可能插在中间；不能把旧 count 之后的尾部视为所有新增项。实际 owner 是 `RebuildCache`，旧 `AppendNewArchetypes` 描述已失效。
- **archetype 数量代替全局版本号**：`ArchetypeCount` 直接用 archetype 数组长度，语义更清晰。
- **filter mask 预计算到构造时**：`_requiredMask`/`_excludedMask`/`_anyMask` 在 Query 构造时一次性计算为 readonly 字段，匹配时直接使用。
- **512-bit ComponentMask 手动展开**：8×ulong 逐个比较，手动展开无循环。在 <64 组件的典型场景下只需 1 条 AND 指令。
- **只记录物理追加**（2026-12-13）：World 创建的所有原型共享一个 `Archetype.SegmentGrowth`，不反向持有整个 World；独立测试原型可不传。`GrowChunked` 每成功追加一段立即递增，后续段分配失败也不会漏报。flat 扩容不计，晋升本身仍为 chunk 0，不计。无需给每次结构操作打版本，也不再保存每 query 的平行计数数组。

## 认知模型

按描述复用 QueryCache，按原型数确定是否重新匹配，按追加计数确定是否需要复核视图。只有**无变化的检查**是常数时间，消费 views 仍要逐块取列、遍历实体；测量见 `kb-core-ecs.md`。

## 入口

- `src/MiniArch/Core/QueryCache.cs`：`EnsureRefreshed()`、`Refresh()`、`RebuildCache()`、`RebuildChunkViews()`；`Matches` 是 private
- `src/MiniArch/Core/World.QueryCache.cs`：`GetOrCreateQueryCache` 的单缓存发布、archetype snapshot 发布
- `src/MiniArch/Core/Archetype.Storage.cs`：`GrowChunked` 记录物理段追加；`WorldAccessTests` 覆盖并发只读刷新与不相关追加
- `src/MiniArch/Core/World.cs`：缓存字段/清理、fresh-world slot guard、`ArchetypeCount` 属性
- `tests/MiniArch.Tests/Core/QueryTests.cs`：热缓存复用/零分配、冷启动并发等价描述共享、仅有 query 的 World 初始化拒绝
- `tests/MiniArch.Tests/Core/QueryFilterTests.cs`：类型集合规范化、Any 顺序、Exact 隔离、等价描述共享同一 cache

## 坑点

- 不要把有序 archetype snapshot 当成 append-only 数组；旧文档中的增量尾扫不适用于当前 `RebuildCache`
- `Refresh` 支持并发只读；结构写入必须独占，不能和读取并发。计数不能早于快照发布，否则另一个 reader 会误用旧 views。
- `RestoreState` 回滚逻辑行，不移除原型或物理段，不回滚追加计数。若将来允许缩段，匹配段总数不变就不能再证明每个原型都没变。
- flat 晋升保留 chunk 0 的含义，不表示用户可跨结构操作借用 ChunkView 或 Span。详见 `kb-chunk-storage.md`。

## 竞品对比

| | miniArch | Arch | Friflo |
|---|---|---|---|
| 失效检测 | 原型数 + World 段追加计数 | Archetypes 集合 hash code | archetype 数量比较 |
| 重建策略 | 数量变化时全量匹配；chunk 数变化时仅重建 views | 全量重建 | 增量 append |
| 匹配算法 | 8×ulong 手动展开 | uint[] + SIMD Vector | Vector256 / 4×long fallback |
