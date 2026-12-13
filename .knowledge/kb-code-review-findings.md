---
title: 代码审阅发现
module: Meta
description: 审阅前必读的当前风险、已修复真 bug 回归索引与已排除非 bug 猜想；只保留结论和验证入口
updated: 2026-12-13
---
# 代码审阅发现

## 这个模块是干什么的

- 审阅前先查本页，避免重复报告已经修复或已证伪的问题。
- 真 bug 只记录 witness、修复边界和回归测试；推理细节留在代码/测试。
- 非 bug 必须保留“位置 / 猜想 / 结论 / 验证”四字段。
- 不保存会随提交漂移的全套测试总数、旧行号或一次性性能数字；当前门禁看本轮 evidence 与 `kb-safety-proof.md`。

## 架构

- 核心组成：
  - "当前未修风险"：已知但未修的问题及其边界。
  - "已修复的真 bug 索引"：按审阅轮次分组，每行是 `BUG_` 回归测试 / witness / 修复边界。
  - "已验证安全的模式（非 bug）"：按模块分段，每行是 位置 / 猜想 / 结论 / 验证。
- 数据流：审阅产生猜想 → 先在本页按测试名、符号或关键词搜索 → 新的真 bug 写 `BUG_` 测试并进索引，新的非 bug append 到对应模块段（AGENTS.md §6）。

## 当前未修风险

### Snapshot.Load 对输入流没有总字节预算（P2，待容量合同）

- **位置**：`WorldSnapshot.Load(Stream)` 在检查 magic、version、CRC 和 v5 元数据前，先用 `stream.CopyTo(MemoryStream)` 读到 EOF。
- **风险**：不可信或不终止的输入流可使缓冲区持续扩张，先耗尽内存；现有 slot/schema/archetype 数量限制只在完整复制后生效，不能约束这一步。
- **决策边界**：目前没有公开文档、测试或生产调用证明 >256/512 MiB 存档应可加载，也没有有依据的默认总字节预算；`MaxReasonableSlots=256M` 仅限 slot 数，不能直接换算为文件预算。本轮不任意添加可能拒绝既有合法 v5 存档的上限；确定支持的最大存档规模后，应对 seekable/non-seekable 流均做有界读取与回归。此项是静态可达风险，尚无动态大流复现/修复。

### 并行 Query 零分配测试间歇失败（P3，未定位；所有者决定暂不调查）

- **位置**：`ParallelQueryAllocationTests.BUG_parallel_query_steady_state_allocates_zero_bytes(route: 2, ...)`，子进程 `matrix 2 delegate` 偶发测得 **776 B**（期望 0）；2026-11-30 wave 1 的一次全量 Release 运行中 `useStruct: True` 变体（`matrix 2 struct`）也失败过一次，单独重跑 3×20 次与全量重跑均通过。
- **证据**：2026-11-30 在已提交基线 `eba36f0` 上单独循环该测试类 15 次失败 5 次；改动前后表现一致，因此不是存储/CommandStream/按行分区改动引入。整套 Release 测试单次运行也可能因它失败一次，重跑通过。
- **决定（2026-11-30）**：所有者选择不调查，按已知间歇失败处理；重跑规则见 `kb-test-workflow.md`。
- **未知**：776 B 来自库的热路径（例如某线程首次参与时的工作项/状态）还是运行时（线程池注入、计时器等）尚未区分。若日后要修，先在子进程里按线程/阶段拆分 `GC.GetAllocatedBytesForCurrentThread` 与 `GC.GetTotalAllocatedBytes(true)` 定位来源；若属运行时噪声，应改测量口径而不是放宽为非零阈值。

### World 批量 Destroy/Create 零分配测试间歇失败（P3，未定位）

- **位置**：`FreeListAndDestroyScratchTests.Warm_repeated_batch_destroy_and_create_does_not_allocate`，整套 Release 运行偶发测得 **4024 B**（期望 0）。
- **证据**：2026-11-30 CommandStream 第二轮简化期间 14 次整套运行失败 2 次，单独跑该类 8/8 通过；该改动对 World 只有 XML 差异。
- **未知**：4024 B（约 4000 B 负载 + 24 B 数组头）来自哪里尚未定位；只在整套并行负载下出现，疑似与并行测试共享的进程级状态（如 `ComponentRegistry` 增长）或运行时有关。若要修，先在用例里按 Destroy/Create 两段拆分 `GC.GetAllocatedBytesForCurrentThread`，并在整套负载下复现。处理规则见 `kb-test-workflow.md`。

### Replay 没有通用事务回滚（P2，接受现状）

- **位置**：`World.EntityLifecycle.cs` 的 Replay/ReplayCore 路径。
- **边界**：`FrameDelta.Validate()` 能在 Replay 前拒绝结构损坏的 wire，但不能证明 target World 与 delta 历史兼容；reservation 首步不兼容（含把 real-id delta Replay 回其 producer）现已在 allocator mutation 前失败，但若 Replay 在后续操作中发生 target-world 契约错误或灾难性异常，已执行操作仍不会自动回滚。2026-11-30 起 Replay 在目标 cell 内解析 Entity 字段，不可解析的嵌入 placeholder 在组件写入之后才抛——同属这条边界，`Validate()` 会预先拒绝。
- **当前策略**：不可信 wire 先 Validate；peer 从共同检查点/frame 0 沿完整历史 replay；需要强事务的调用方在外层使用 World snapshot/checkpoint。
- **不做**：本轮不引入通用 dry-run shadow World 或 rollback journal。

CommandStream 的占位符/布局守卫（FieldKinds 探测 + flag 扫描器）修复了 lockstep 分叉路径（P0#1/P0#2），`Validate()` 覆盖仍保留的组件存在性等语义违规；nested Entity 现在由完整递归 offsets 合同支持，零校验 Submit 的存在性违规仍在 apply 期抛（部分应用），且不把 Submit 或 Replay 提升为灾难性异常下的通用事务。

## 已修复的真 bug 索引

### 2026-12-01 CommandStream 五文件审阅（epoch 同步）

对 `CommandStream.cs`、`.Record`、`.Pending`、`.ComponentStore`、`.Submit` 做独立只读审阅，报出 2 个真 bug，均在主线程用 witness 程序复现、先写失败测试再修。

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `CommandTimelineTests.BUG_Placeholder_lookup_survives_another_deferred_streams_clear` | 仅 Debug。两个 `deferredEntities: true` stream 共用一个 World：s1 建 a、b、c，s2 `Clear()`，再 `s1.Add(a)`、`s1.Add(c)`、`s1.Destroy(b)`、`Submit`。修复前 Debug 下 3 个实体、a/c 没有组件、b 没取消；Release 下 2 个实体、都有组件。原因是 `#if DEBUG` 的 `_pendingBatchDeferredEpoch` 盯的是 World 级 `_deferredEpoch`，任何 stream 的 `ResetFrame` 都会推进它 | 删掉整套 DEBUG epoch（字段、`ResetFrame`/`ResolveDeferredCreates` 里的重置、两处查找里的检查）。同一 stream 内它永远不会触发：`seq < _deferredSeq` 已经保证 placeholder 属于本帧 |
| `CommandTimelineTests.BUG_Pending_slot_released_by_unvalidated_replay_stays_rejected_after_more_recording`（`cancelLater` 两种） | real-id stream 建 a 并 Add；另一个 stream Replay 未校验的裸 `Release(a)`；随后本 stream 再 `Create`（或 Create 后 Destroy），`Submit`。修复前 `Submit` 成功、`EntityCount=0` 却留下 1–2 行幽灵行；没有后续录制时则正确抛 “no longer in reserved state” | `CreateImpl` 不再同步 `_submitEpoch`（预留不会释放任何东西，同步只会掩盖外来释放）；`CancelPendingEntity` 只在释放前 epoch 已同步时才重新同步。`_submitEpoch` 的字段注释写明只能在“所有活 pending slot 都已知仍在预留”时同步 |

### 2026-12-01 Replay 组件拷贝读过 delta 末尾

由 Replay 重排的设计评审发现，不是这次引入的：HEAD 也有。未经 `Validate` 的 delta 若声明的组件大小小于组件实际大小，Replay 仍按组件实际大小拷贝。最后一个 op 时，拷贝会读过 delta 末尾：复用的缓冲读到旧字节，按长度精确分配的缓冲则读出数组末尾，违反“未校验 Replay 只保证内存安全”的合同。

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `FrameDeltaAttackSurfaceTests.BUG_replay_set_never_reads_component_bytes_past_the_delta_end` / `BUG_replay_add_never_reads_component_bytes_past_the_delta_end` / `BUG_replay_create_never_reads_component_bytes_past_the_delta_end` | 最后一个 op 声明 Position（8 字节）只有 1 字节，`_length` 之后放 16 个 0xEE 哨兵字节。修复前三条路径都不抛，组件读进哨兵字节 | 每次拷贝前检查组件大小不超过到 delta 末尾的剩余字节，超过就抛 `InvalidOperationException`（“... only N remain in the delta. Call FrameDelta.Validate() before Replay().”）。Set 在缓存的列大小上比较，Add 在 `MoveEntity` 之前检查，Create 逐组件检查（实体已放入原型，属可接受的部分施加）。尺寸不符但仍在 delta 内的旧行为（`Replay_without_validate_accepts_size_mismatch_and_corrupts_data`）不变 |

### 2026-12-01 FrameDelta 解码器 / Validate 重写审阅（提交前修复）

对抗审阅（5 个维度 + 逐条反驳验证）对未提交改动报出 7 条，全部属实、均为低严重度，其中 6 条是文档或死 `using`，已在同一批改动里修掉。唯一的代码问题如下。它只在与类型注册并发时出现，无法确定性复现，所以没有 `BUG_` 测试。

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| 无（竞态，靠走读） | `FrameDelta.ThrowComponentSizeMismatch` 为了选消息又查了一次 `ComponentSizeCache.TryGetSize`。另一线程恰在两次查找之间注册该 id 时，未注册的 type id 会报出“has size 8 bytes, but delta declares 8 bytes”这种自相矛盾的消息，而旧代码报“Unknown component type id”。仍会拒绝该帧，异常类型不变 | 调用方把第一次查到的 `expected` 传进 throw helper（0 表示未注册，组件大小至少 1），决定与消息出自同一次查找 |

### 2026-11-30 wave 2/3 合并后的最终审阅（有序查询 / placeholder map）

同轮的文档与知识库更正（examples 编译、`resolveSlots` 指引、chunk 布局不变量、batch destroy 测试引用）见 `kb-changelog.md` wave 2/3 条的"最终审阅"子项；非 bug 结论在下方对应模块段。

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `UserQueryTests.BUG_OrderByComponent_ignores_empty_archetypes_without_the_key` | `OrderedComponentEnumerator<T>.Initialize` 的 fail-fast 要求每个匹配原型都含 `T`，连**空**原型也查：源 World 有过一个不含 `T` 的实体（Destroy 后留下空 `{Position}` 原型）就抛，而它的 Load 结果（Load 丢弃空原型）或从未建过该原型的 lockstep 副本不抛。空原型是分配历史、不是 World 状态，不能决定是否抛 | 只检查、只读取非空原型（`EntityCount != 0`）；活实体缺 `T` 仍 fail-fast（同一测试后半段）。`src/MiniArch/Query.cs` |
| `PlaceholderMapReuseTests.BUG_submit_after_a_spawn_wave_resets_only_the_frame_prefix` / `BUG_replay_after_a_spawn_wave_maps_only_the_frame_prefix` | 池化的 Submit resolve map（`CommandStream.ResolveDeferredCreates`）与 Replay placeholder map（`World.EnsurePlaceholderMap`）每帧按**峰值**长度填哨兵，Replay 还把峰值长度发布为 `_replayMapCount`。早已存在，不是 wave 回归：一次 1M create 的刷怪波之后，每个后续 Submit 约 137 µs（应约 0.08 µs），Replay 约 448 µs（应约 0.1 µs） | 只重置、只读本帧前缀：Submit 填 `[0, _deferredSeq)`，`ComponentStore.ReplacePlaceholders` 改收以本帧长度为界的 `ReadOnlySpan<Entity>`，`ResolveTrackedSlots` 也以它为界（2026-12-05 起合并进 `ResolveSlots`，遍历本帧的 tracked 表；`_resolveMapPool` 改为常驻的 `_resolveMap`）；Replay 只填到本帧最大 seq，`_replayMapCount = 最大 seq + 1`。数组仍保留峰值长度 |

### 2026-11-30 审阅改写 wave 2/3（有序查询 / API 哨兵）

存储表示收敛没有新的真 bug：退役的并行首读 witness 见 2026-07-25 索引里划掉的行；`ChunkView.GetSpan<T>` 缺组件时的 Release 失败方式统一是合同变化，见非 bug "Query / ChunkView / 有序查询"段。

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `UserQueryTests.BUG_OrderByComponent_ties_do_not_depend_on_storage_history` / `BUG_OrderByComponent_ties_match_between_source_and_loaded_world`（+ 合同 `Reenumerating_an_ordered_component_query_does_not_allocate`） | `Query.OrderByComponent<T>` 只按调用方 comparison 排序，相等键的顺序取决于物理行序与排序算法：base `354f9ad` 上同值实体按存储/排序历史排列（期望 `[0, 1, 2, 3, 4, …]`，实得 `[0, 72, 71, 70, 69, …]`）；一次 swap-remove 后源 World 与其 Load 结果顺序不同（`[0, 2, 4, 6, 8, …]` vs `[2, 4, 6, 8, 0, …]`） | `ComponentSortEntry<T>.Order`：先比调用方 comparison，相等再比 `Entity.Id`（活实体唯一，所以是全序）；`(值, Entity)` 按 chunk 读进 pooled buffer，`Span.Sort(Comparison)` 排序，比较 delegate 每次 `OrderByComponent` 调用只建一次。删除 `OrderByComponent(IComparer)`、两个 `OrderByComponentDescending` 与 `ComparisonCache`（降序 = 反转 comparison）（`3111d75`） |
| `PublicApiSentinelTests.BUG_PublicApi_surface_records_public_constructors` | 哨兵对所有成员用 `!IsSpecialName` 过滤，而每个 `.ctor` 都带 specialname：baseline 从未记录构造函数，`CommandStream(World, bool)` 的二进制破坏与 `World` 构造参数改名都不会让哨兵失败（修复前：`Assert.Contains` 找不到 `"Constructor: World("`） | 构造函数用 `GetConstructors(Public \| Instance)` 单独收集，`!IsSpecialName` 只用于方法；两个约束显示重载合并为一个 `FormatConstraints`。baseline 重生成，多 8 行 `Constructor:`（`d16dd55`）。重生成命令见 `kb-test-workflow.md` |

### 2026-11-30 审阅改写 wave 1（存储 / CommandStream / Query / 持久化）

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `ArchetypeCapacityTests.BUG_max_initial_archetype_capacity_world_creates_entity_with_2048_byte_component` / `BUG_first_create_with_max_initial_archetype_capacity_allocates_at_most_one_segment`（wave 2 前名为 `BUG_max_chunk_capacity_*` / `BUG_first_create_with_max_chunk_capacity_*`） / `BUG_promotion_allocates_only_the_segments_it_needs` / `BUG_clone_and_load_keep_the_source_chunk_layout(clone\|load)`；`ArchetypeTests.BUG_constructor_capacity_is_clamped_to_one_segment_and_rows_map_after_promotion` / `BUG_bulk_allocate_above_segment_capacity_promotes_instead_of_growing_flat`；`ChunkLayoutParityTests.BUG_replayed_frame_reproduces_submitted_chunk_layout` | `Archetype` ctor 按 `chunkCapacity` 直接分配（`1<<20` + 2048 B 组件首个 Create 抛 `OverflowException`；8 B 组件一个实体占约 16 MB）；晋升只看当前容量，批量 `EnsureCapacity`（Clone/Load/Replay 预扫描/CreateMany）把 flat 长过一段，`ConvertToChunked` 再一次切多段，于是 host Submit `[256, 45]` 而副本 Replay `[301]`；晋升后 `GrowChunked(required - _count)` 多分配一段 | ctor 夹到 `segCap`；`EnsureCapacity` 在 `max(required, 2·cap) > segCap` 时晋升，随后 `GrowChunked(required - Capacity)`；晋升恒出一段（wave 2 起是零拷贝的 `PromoteToChunked`：flat 长到一段后直接成为 segment 0）。flat 因此恒不超过一段，非空 chunk 行数序列只取决于当前行数与段容量（`GetChunkRowCount` 从 `_count` 现算；`Direct_create_submit_clone_and_load_share_one_chunk_layout`）；只有空尾段个数（`ChunkCount`）取决于峰值，不在合同内（2026-11-30 最终审阅更正旧说法"只取决于峰值行数"）。见 `kb-chunk-storage.md` |
| `CommandStreamTests.BUG_real_id_replay_grows_entity_records_geometrically` | `PreScanForCapacity` 每帧把 `_records` 精确扩到 maxId+1：镜像逐帧 Replay 增长中的 real-id 流，200 帧里 `EntityCapacity` 变化 194 次（每个新峰值帧 LOH 分配+拷贝） | 删除 `PreScanForCapacity`/`_replayCreateCounts`；Replay 只经 `EnsureReplayReservation` 走倍增 `EnsureEntityCapacity`，少一次 decode pass |
| `FrameDeltaTests.BUG_reused_SnapshotInto_target_grows_geometrically` | 本轮 `6f00733` 把 `EnsureCapacity(hint)` 移进 `SnapshotInto`，而 `FrameDelta.EnsureCapacity` 按 hint **精确** `Array.Resize`：复用 target 每帧略增长时每帧重分配并拷贝旧内容（O(N²)，>85 KB 进 LOH） | `EnsureCapacity` 与写入期 `Grow` 共用一个 `Reallocate`：至少翻倍、上限 `MaxFrameBytes`、只拷已写前缀（`354f9ad`） |
| `WorldDiffTests.BUG_WorldDiff_ignores_a_padding_only_difference_like_the_checksums` / `BUG_WorldDiff_treats_any_nonzero_bool_as_true_like_the_checksums`；`WorldDigestTests.BUG_WorldDigest_ignores_a_padding_only_difference_like_the_checksums` / `BUG_WorldDigest_treats_any_nonzero_bool_as_true_like_the_checksums` | 诊断与 checksum 对"值相等"定义不同：两个 `Checksum()` 相等的 World 在 `WorldDiff` 报 `ValueDifferent`、`WorldDigest` 不同（只差 padding 或 bool 0xFF）；Digest 还按运行时 id 与 `FullName` 排序，随注册顺序变化 | `WorldDiff` 保留 raw `SequenceEqual` 快路，不等时经缓存的 `ComponentPlan` 比值（无 plan 的类型退回 raw）；`WorldDigest` 改为 `IncrementalHash` 流式哈希：类型按 AQN identity 排序、组件值走 canonical 编码；删除 `HashBuilder`/`DigestHelper`。fresh-process 注册顺序测试同时比 digest |
| `TrickyEdgeCaseTests.BUG_nested_auto_layout_field_is_rejected_at_storage_like_a_top_level_one`（+ `Enum_and_primitive_fields_are_accepted_at_any_depth`） | 存储准入只看组件自身的 `StructLayout`；`struct Outer { AutoInner I; }` 能 Create 并以 raw bytes 经 FrameDelta/Clone 传播，到 Save/Checksum 才抛 | `ComponentLayout.FindAutoLayout`（缓存的递归字段走查，enum/primitive 任意深度豁免，InlineArray 经元素字段）在 `ThrowIfManagedComponent` 中拒绝并点名嵌套类型。行为变化：`DateTime`/`DateTimeOffset`/`ValueTuple` 字段现在在 Create/Add 时被拒 |
| `WorldSnapshotTests.BUG_schema_import_accepts_a_pointer_field_struct_like_storage` | `ComponentSchema.Import` 用自写的 `TryFindManagedMemberType`，把指针字段当托管成员拒绝，而 `World.Create` 接受同一类型 | Import 改用唯一的托管谓词 `ComponentLayout.IsManaged`；检查顺序：开放泛型 → 非值类型 → byref-like → `void`/`Nullable` → `IsManaged` |
| `CommandStreamTests.Contract_real_id_self_replay_is_rejected_before_any_mutation`（3 例，**合同反转**，取代 `BUG_Replay_existing_reservation_does_not_double_count_reserved_entity`） | 旧合同允许 producer 把自己的 real-id Snapshot Replay 回自己（`EnsureReplayReservation` 豁免"已被 producer 预留"的 slot，并为此修过重复计数 bug）；这让同一帧在 producer 上应用两次，且帧内取消过 immediate 实体时会在 `Reserve(旧版本)` 半途失败（审阅 C5） | 豁免删除（`c7bfabe`）：real-id Reserve 只接受匹配 free-list slot 或紧邻 fresh slot，其他一律在任何 allocator mutation 前抛 "outstanding reservation on the target..."。producer 用 `Submit` 应用自己的帧；中继/镜像 Replay 到另一个 World 或反序列化副本 |
| `DeferredCreateTests.Entity_id_mode_is_fixed_at_construction`（合同；混用模式 witness 已不可表示） | 可写 `DeferredEntities` 允许一帧先录 placeholder create 再录 real-id create；real-id `Snapshot` 按 batch 顺序发 `Reserve(1,1) … Reserve(0,1)`，`Validate()` 通过但新副本 Replay 抛 "cannot be reserved"（审阅 C4） | entity-id 模式改为构造参数（`6f00733`），混用帧不可录制；删除 `ThrowIfSnapshotHasImmediateEntities` 与 real-id 模式的 deferred 解析分支 |
| `ParallelQueryTests.ForEachChunkParallel_splits_by_rows_and_skips_empty_views` / `ForEachChunkParallel_wraps_a_single_partition_failure_in_AggregateException`（合同） | 按 view 数路由：`views >= CPU` 时空 view 也回调（16 CPU 上 16 次空回调），单分区快路直接调用、异常裸抛且不隔离上下文；一个大原型 + 多个空原型的偏斜负载无法并行 | 单一按行分区路由；空 view 不回调；失败一律 `AggregateException`，回调一律在捕获的 EC 下运行。见 `kb-parallel-query.md` |
| `FrameLookupTests.Absent_key_lookup_after_an_exact_key_hint_does_not_probe_every_key` / `Default_build_over_many_rows_with_few_keys_keeps_the_key_table_small`（合同）；`BUG_constructor_rejects_invalid_capacity` / `BUG_EnsureCapacity_rejects_invalid_capacity` 新增 `(1<<29)+1` 用例 | key 表可 100% 满载：精确 key hint 后查不存在的 key 要比较全部 key；默认 lookup 在 1M 行、少量 key 上失败 14 次全量 pass，key 表涨到 262 144 槽 | key hint = 不同 key 数，表 `CeilPow2(2n)` 槽、负载 ≤ 0.5（key hint 上限 `MaxCapacity/2 = 2^29`）；`Build` 先按匹配行数预分配行，只增长 key 表；`TryBuild` 行不够时 O(views) 提前返回 false |
| `WorldSnapshotTests.CaptureState_amortizes_payload_growth_while_the_slot_table_grows`（合同） | rollback ring 跟着增长中的 World 时，pooled payload 的 Records/FreeIds 每次按精确大小重分配（64 帧分配 1 225 728 B） | `WorldStateSnapshotPayload.GrowDiscarding<T>`（Records/FreeIds 与各 backup entry 的 Entities/Data）翻倍且丢弃旧内容；`ArchetypeBackups` 不翻倍，只在原型数增加时保留式 `Array.Resize` 到恰好 `_archetypes.Count`；删除三个 `Ensure*`。每个 pooled payload 最多保留约 2× slot 数 |

### 2026-11-30 回滚路径稳态零 GC 与按容量拷贝

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `WorldSnapshotTests.BUG_CaptureState_stays_zero_alloc_when_an_archetype_toggles_empty` | `World.CaptureState` 跳过空原型，backup entry 下标随占用平移，旧 `CopyFromNonChunked/CopyFromChunked` 按列数/缓冲大小重分配。修复前 64 帧切换分配 4 352 B（`RollbackState.Perf`：68 B/帧）；旧零分配测试只用静态 World | entry i 固定对应 `_archetypes.Values` 第 i 个原型（只追加 = 创建顺序；不能用排序插入的 `_archetypeSnapshot`），空原型记 `Count=0`、Restore 跳过 |
| `WorldSnapshotTests.BUG_Replay_after_RestoreState_reuses_placeholder_map_without_allocation` | `RestoreState` 把 `_replayPlaceholderMap` 置为空数组，回滚后首个带 placeholder 的 Replay 重新分配（536 B/回滚） | 只清 `_replayMapCount`；`ReplayCore` 从局部 `mapLen = 0` 起步并在读取前重置 sentinel，旧映射不可解析 |
| `WorldSnapshotTests.Capture_backs_up_live_rows_not_archetype_capacity` / `Chunked_archetype_restores_live_rows_after_peak_and_growth`（契约，非 BUG） | 旧 Capture 拷整块 `_data`（容量）与 chunked 每段完整数组（含尾部空段），Restore 只读前 `count` 行；原型容量不收缩，峰值后 capture 仍按峰值付费 | 统一为单一 packed 格式（`Archetype.ComputePackedBackupLayout` → `CopyToPackedBackup` → `RestorePackedBackup`，2026-11-30 由 `*FlatBackup` 改名），flat/chunked 同一路径；删除 chunked 专用 backup 字段与 `SourceCapacity`。`RestoreState` 的 `RecalculateReservedCount()` 改为直接置 0（Capture 已拒绝 reservation），`Debug.Assert(CountReservedSlots() == 0)` 保留不变量。证据：`RollbackState.Perf` 与 Hero 门禁，见 `kb-perf-harnesses.md` |

### 2026-11-07 Get/GetRef 缺组件报错

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `RobustnessTests.BUG_Get_and_GetRef_missing_component_name_the_entity_and_type`（取代钉住旧异常类型的 `Get_component_not_present_throws`） | `World.Get<T>`/`GetRef<T>` 用 `GetComponentIndexFast` 直取列号；活实体缺 `T` 时 Release 只抛裸 `IndexOutOfRangeException`，不指明实体和组件。XML 注释还写“无版本/边界检查”，与实际的存活检查不符 | 与 `World.Set<T>` 共用 `TryGetComponentIndex` + `ThrowComponentNotFound<T>`，抛 `InvalidOperationException`（含实体与类型名）。只多一次可预测分支，抛出点不内联；`EntityAccessor` 与 `ChunkView.GetSpan` 仍是 Debug-only 断言的显式快路径（`kb-design-rationale.md` §3.11），不在本次范围；`GetSpan` 自 2026-11-30 起在 Release 两种存储模式都抛 `IndexOutOfRangeException`，见 wave 2/3 条 |

### 2026-10-12 运行时生命周期与命令流审阅

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `TrickyEdgeCaseTests.BUG_disposed_world_clone_does_not_silently_return_an_empty_world` / `BUG_disposed_world_snapshot_save_does_not_write_an_empty_world` / `BUG_disposed_world_checksums_do_not_report_an_empty_world` / `BUG_disposed_world_diagnostics_do_not_report_a_valid_empty_state` | `World.Dispose()` 清空内部状态后，`Clone`、`WorldSnapshot.Save`、双 checksum 和诊断/统计入口可把已销毁 World 当作有效空 World 输出 | 在会导出/证明完整 World 状态的入口先检查 disposed；Save 在写首字节前拒绝，原始 World 不被修改。`EntityCount`/`EntityCapacity` 等轻量计数属性不纳入状态导出合同（`GetStats` 已于 2026-11-30 删除，测试中对应断言随之移除） |
| ~~`CommandTimelineTests.BUG_Deferred_snapshot_rejects_cancelled_immediate_batches`~~（**已退役**：2026-11-30 entity-id 模式改为构造时固定，"先 immediate 后切 deferred"的帧不可表示，测试删除） | immediate Create→Destroy 仍改变 source allocator；随后切换 `DeferredEntities=true` 时，`Snapshot`/`SnapshotInto` 跳过已取消 batch，漏掉 Reserve+Release，下一帧 lockstep 分叉 | 当时：deferred snapshot 的混用守卫检查所有 immediate batch（含 canceled）。现在：`ThrowIfSnapshotHasImmediateEntities` 已删除，见 2026-11-30 条 |
| `FrameDeltaAttackSurfaceTests.BUG_Validate_rejects_operations_after_destroy` | 不可信 wire 在 Destroy 后对同一完整 Entity 再 Add/Set/Remove，旧 `Validate()` 放行，Replay 已销毁句柄时抛错并留下部分应用 | `Validate` 仅在本 delta 内按完整 `(Id,Version)` 追踪 Destroy 并拒绝后续非 Destroy 操作；`Repeated_existing_destroy_is_idempotent_in_local_and_imported_deltas` 保留重复 Destroy 幂等，`Validate_allows_operations_on_recycled_entity_with_new_version` 保留代际复用。目标 World 历史兼容与通用事务回滚仍不在此守卫内 |

### 2026-10-11 批量 Destroy 分组 scratch 过量分配

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `FreeListAndDestroyScratchTests.BUG_Destroy_batch_group_scratch_tracks_archetypes_and_grows_when_needed` | `EnsureDestroyBatchCapacity` 把仅按 archetype group 索引的四个数组与 per-candidate 数组一起按实体数增长；单原型 128 个实体也分配 128 个 group slots | group 容量改用候选数与 World 原型数的较小上界，candidate 容量独立保留。旧库 witness 的容量断言为 128 > 16，修正后同时覆盖后续 20 个 group 增长；不改变生命周期/压缩语义。最终性能证据见 `kb-safety-proof.md` |

### 2026-10-10 并行 Query 稳态分配

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `ParallelQueryAllocationTests.BUG_parallel_query_steady_state_allocates_zero_bytes` / `BUG_nested_prebuilt_queries_preserve_rows_and_allocate_zero_bytes` | `Query.ForEachChunkParallel` 即使缓存 callback 或使用 struct，捕获 closure 与每次 `Parallel.For` 仍产生垃圾；空/单分区提前返回也分配，nested fallback 又分配数组 | `ParallelQueryRunner` 复用调用独占 state / 原生 ThreadPool 工作项，nested 以 0-worker 复用同一执行链；最后通知完成的 tail ack 后才清理引用和归还。预热后严格测全进程分配 0 B；上下文、异常 join/复用、并发及小池合同同文件守卫。初始化/增长/用户回调边界见 `kb-parallel-query.md` |

### 2026-10-10 CommandStream 回滚时间线与 CreateMany 消费一致性

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `CommandTimelineTests.BUG_Pure_set_frame_is_rejected_after_restore_at_every_consume_entry` / `BUG_Stale_clear_cannot_release_another_streams_identical_reservation` | 旧活跃帧在 Restore 后继续消费或 stale Clear 误释放被其他 stream 复用的同一 reservation | World 成功 Restore 推进时间线；consume 与 reserve/Clone/pending cancel 拒绝旧帧（普通 existing-entity record 可 append 但仍无法消费）；`Clear()` 只丢旧 buffers，可复用 stream |
| `CommandTimelineTests.BUG_Capture_rejects_outstanding_reservations_without_recycling_an_existing_snapshot` | Capture 的 real-id reservation 边界 | 租借 snapshot payload 前拒绝仍被预留的 id，不把纯 Set/deferred-only 帧误判为必须排空 |
| ~~`CommandTimelineTests.BUG_CreateMany_group_contract_is_consistent_across_consumers` / `Fully_cancelled_CreateMany_group_does_not_require_a_live_archetype`~~（**已退役**：2026-11-30 `CreateMany` 与 `CreateManyGroup` 机制整体删除，`57d784f`） | 旧 Submit 拒绝修改/重复 writer 类型，但 Snapshot emit 可先去重，产生差异 | 当时：各 consume 入口共同 preflight live CreateMany group。现在无此 API；批量创建走 `Create()`+`Add<T>()` 与 homogeneous run |
| ~~`CommandTimelineTests.BUG_Recycled_frozen_pending_map_does_not_treat_live_entities_as_pending`~~（**已退役**：2026-11-30 async API 与 `FrozenState` 删除，不再复用 frozen spare，测试删除） | async SwapOutState 复用 frozen spare 时清零 `PendingBatchCount`，却保留稀疏 id→batch map；旧索引若落在新 pending id 范围，live source 的 Clone 丢 Position/抛错或 Set 静默丢失，曾使 async soak Clone 路径越界 | `TryGetPendingBatch` real lookup 先要求 `batchIdx < PendingBatchCount` 再验实体身份；不清整张 map、不改 dedup。Clone/Set 两分支回归；原失败种子的最终集成复验见 `kb-safety-proof.md` |

**阅读边界（2026-10-10）**：下列历史行中涉及 `AddChild`/`RemoveChild`、`HierarchyTable`、层级诊断、子树克隆与父子循环的能力及对应测试已退役；这些 witness 保留供追溯，**不是当前 API 或仍应运行的测试目录**。组件内普通 `Entity` 引用、nested placeholder、非层级 Clone、异步/回滚/Query 的修复与覆盖仍有效。当前迁移单一入口：`kb-hierarchy-runtime.md`。

### 2026-10-06 跨 World 注册顺序影响默认 Query

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_snapshot_load_order_preserves_default_query_and_clear_reuse_order` / `Query_orders_multi_component_sets_by_identity_even_when_ids_are_reversed` | `World.QueryCache.cs` 按共享 registry 的 `ComponentType.Value` 排 archetype；独立进程以 AB/BA 顺序加载不同 v5 存档时，同一 World 默认 Query 顺序反转，`Clear(query)` 的 free-list 回收次序及后续 Create ID 也可能分叉 | 仅在新 archetype 发布时按每个组件集合内部已排序的稳定类型身份序列插入；运行时 Signature、组件存储 ID、FrameDelta wire 和 Query 稳态枚举路径不变。同一 archetype 内仍按物理行顺序。 |

### 2026-10-06 CreateMany 高组件 ID（已退役）

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| ~~`BUG_CreateMany_accepts_component_id_above_511` / `CreateMany_rejects_duplicate_high_component_id`~~（2026-11-30 随 `CreateMany` 删除；高 ID 的 pending create 路径改由 `HighComponentIdCommandStreamTests.Pending_create_accepts_component_id_above_511` 覆盖） | `CommandStream.Pending.cs` 将 512-bit mask 的非 canonical（合法 global ID≥512）误判为 writer 重复类型 | 当时：Materialize 独立检查重复类型，合法高 ID 交由既有 non-canonical archetype resolver |

### 2026-10-05 Create 缓存与 fresh-world 初始化

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_alternating_worlds_reuse_warmed_Create_archetypes_without_allocations` | 进程级 `CreateArchetypeCache<T...>.Entry` 在两个 World 交替 Create 时持续 miss/分配 | `World.Create.cs` 的泛型组合只持有 static 整数 ID，每个 World 独立缓存 archetype；预热后跨 World 交替 Create 零分配，静态侧不保留 World |
| `BUG_snapshot_slot_initialization_rejects_reused_world_without_losing_archetypes` | 旧内部 `Reset` 可清掉用过的 World 的 archetype，而旧 snapshot 仍可能引用它；缓存与注册表脱节 | Load/Clone 只在新 World 调 `InitializeSnapshotSlots`；复用已有 World 时在 mutation 前拒绝，原 World 和 rollback snapshot 可继续使用。`RestoreState_preserves_warmed_create_caches_without_allocations` 保证回滚不清缓存 |
| `BUG_snapshot_load_and_clone_keep_destroy_scratch_lazy` | 原 `Reset` 会释放构造时按总 slot 数预分配的 destroy scratch；改为新 World 初始化后，Load/Clone 曾长期保留这些不需的数组 | Load/Clone 从零容量 World 起步，`InitializeSnapshotSlots` 只扩 entity records/free list，批量 destroy scratch 仍按实际操作延迟分配 |

### 2026-09-06 Watch identity + legacy checksum association

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_Checksum_preserves_entity_component_association_across_physical_row_order` | legacy `Checksum()` 先独立排序 entity id、再按 physical row 写 component，两个 world 可交换 entity→value 对应仍得到相同 hash | entity id 与全部 component column 保持同一 physical row 顺序；继续排除 empty archetype/free-list 等 legacy 观察域 |
| `BUG_ChangeWatch_recycled_entity_does_not_inherit_previous_generation_baseline` / `BUG_ProjectedChangeWatch_recycled_entity_does_not_inherit_previous_generation_baseline` | baseline 仅按 id 保存，Destroy 后复用同 id 的新 Entity 会获得前一 generation 的 oldValue | dense value baseline 旁保存 version；仅完整 `(Id,Version)` 匹配时读取 oldValue，否则为 default。2026-11-30 起两测试都作用于同一个 `ChangeWatch<TComponent, TValue, THandler>`（恒等 vs 投影），wave 3 起都在 `UserApi/ChangeWatchTests`（测试名保留） |
| `BUG_TransitionWatch_recycled_entity_reports_exit_and_enter` | membership 仅比较 id，Destroy+Create 同 id 被静默为无变化 | membership 同时保存 version（2026-11-30 起为 `EntityVersionSet` 版本成员表，取代 dense epoch marks）；不同 generation 输出旧 Exited 后新 Entered |

### 2026-08-30 CommandStream Clone 固定容量 scratch buffers（部分层级测试退役）

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_clone_preserves_more_than_32_direct_children`（退役层级测试） | `GetVirtualChildren` 只写固定 32-slot buffer，容量满后静默忽略；包含 33 个直接 child 的合法 source 最终只克隆 32 个，违反 deep-clone 全子树契约 | virtual-child buffer 改为 `ArrayPool` 数组的 ref owner，写满时用既有 `GrowPooled` 扩容；同一数组在各 DFS 节点复用并由唯一 finally 归还 |
| `BUG_clone_grows_cycle_detection_for_more_than_32_descendants`（退役层级测试） | Clone 的 visited buffer 固定租 32 slots，追加第 33 个 descendant 前不扩容，合法深树会抛 `IndexOutOfRangeException` | 每次 append 前按需增长 visited；cycle 检测、显式 DFS stack 与零稳态 GC 语义保持不变 |
| `BUG_clone_materialized_source_with_more_than_64_components` | `CloneMaterializedComponents` 在构造会自动扩容的 merger 之前，先把 source archetype 全部 component 写入三组固定 `stackalloc[64]`；合法的第 65 个 component 会抛 `IndexOutOfRangeException` | ≤64 的常见路径继续 stackalloc；更大 archetype 的三组初始 scratch arrays 改从 `ArrayPool` 获取，并在唯一 finally 与 merger 自有增长数组分别归还。2026-12-01 起 merger 与 scratch arrays 一并删除：archetype component 逐个 `CommitBatchComponent` 进可增长的 batch 链，不再有 64 上限；回归测试保留 |

### 2026-08-15 nested Entity offset reconstruction

- **结论**：nested Entity 是合法 unmanaged component contract；风险在于 source 与 Replay 使用不完整或不一致的 Entity offsets，导致 placeholder 解析分叉。5.2 通过递归 actual CLR offsets、InlineArray stride、recursion stack、sort/dedupe/bounds 统一发现路径解决。
- **回归入口**：`NestedEntityComponentTests`（普通 nested、generic wrapper、InlineArray、深层、Snapshot/Replay、Clone、Auto 与 placeholder 边界）以及 `BUG_nested_entity_record_resolves_real_entity_and_submits`、`BUG_nested_entity_pending_batch_resolves_placeholder_at_submit`、`BUG_clone_imports_nested_entity_layout_and_deep_inline_values`。
- **历史边界**：Entity-bearing `LayoutKind.Auto` 与真正无法解析的布局仍 fail-fast；旧 P0#2/P0#3 是“漏扫导致 source/Replay 不一致”的防线，不是“nested 必须拒绝”的规则。

### 2026-08-06 零校验重构审阅（T2 系列，Validate() + 库能力守卫）

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| P0#1：占位符静默落库分叉 | non-deferred 帧（`_deferredSeq==0`）伪造 `Entity(-1,seq)` 引用经 store/batch 静默写入 World；Snapshot 产出含坏值 delta；副本 Replay 的 Add/Set/Create op 端 `GetOffsets`+`ResolveInPlace` 抛 "Unresolved placeholder" → 源端静默、副本抛错 = **lockstep 分叉** | `FieldKinds<T>` 泛型静态探测（record 期 5 咽喉点，static readonly bool 1 读 1 分支）+ 帧级 flag + Submit/Snapshot/async 扫描器（reserve/materialize/emit 前原子拒绝，last-wins 语义）；占位符原子拒绝由已恢复的 8 个 `BUG_*` 测试锁定 |
| P0#2：nested Entity offsets 漏扫导致分叉 | 历史实现只发现 top-level Entity；nested Entity 值可在 source 落库，但 Replay 端无法按同一完整 offsets 解析 | 5.2 `EntityFieldResolver` 递归验证并收集完整 actual CLR offsets；source、Snapshot、Validate、Replay 与 Clone 共用缓存，Entity-bearing Auto 与真正无法解析的布局仍在 mutation 前拒绝 |
| P0#3：Clone raw 导入绕过 marker fast path | World 组件中的 `Entity(-1,seq)` 占位符可经 `CommandStream.Clone` 的 raw `ReadComponentRaw→CommitBatchComponent` 导入 batch；泛型 record 探测（`FieldKinds<T>` + `WritePendingComponent`/store Add/Set）未覆盖 → 帧 flag 保持 0 → 旧实现可能静默导入 placeholder 或漏掉 nested 值，Snapshot 产出 `Validate()` 拒绝的 delta（P0#1/P0#2 的 Clone 变体） | 非泛型 raw 探测 `FlagFrameIfMayContainPlaceholder(ComponentType, ReadOnlySpan<byte>)` 使用 `GetOffsets` 检查任意深度 Entity 字段；Auto 或真正无法解析的布局保守置 flag，但在 consume 扫描器中才抛。探测点 = `CloneMaterializedComponents` 叠加 store overlay（`OverlayEntityEntries`）后对 clone 链最终有效 values 统一探测（2026-12-01 起 `ComponentMerger` 已删除）；`CopyComponentsFromBatch` 的字节源已由提交路径探测。回归测试：`BUG_clone_imported_placeholder_is_rejected_by_default_submit` / `BUG_clone_imported_placeholder_is_rejected_by_default_snapshot` / `BUG_clone_imports_nested_entity_layout_and_deep_inline_values` |
| P0#4：async real-id delta 为已取消 deferred batch 伪造 allocator 事件 | deferred 模式（当时 `DeferredEntities=true`）下 pending Create 被取消时从未触碰 source allocator，`ResolveDeferredCreates` 也有意保留其 placeholder；但 async real-id writer 仍发 `Reserve(placeholder)→Release(placeholder)`，replica 会真实分配并释放一个 slot。若后面有 live Create，Replay 立即 reservation mismatch；即使全取消，下一次 Create 也出现 source `Entity(0,v1)` / replica `Entity(0,v2)` 分叉 | real-id budget、upper bound 与 writer 统一跳过 `BatchCanceled && BatchEntities[i].IsPlaceholder`；immediate real-id cancellation 仍保留 Reserve+Release 以镜像 source 已发生的 reserve/release。~~`BUG_async_real_id_delta_omits_cancelled_deferred_batches`~~（2026-11-30 随 async 删除：deferred stream 不再产出 real-id delta，该 witness 不可表示；immediate real-id 取消的 Reserve+Release 由 `Prepared_wire_and_typed_apply_preserve_cancelled_batch_parity` 守卫）曾锁定 async wire 不含 cancelled placeholder，且 Replay 收敛、下一 id/version 一致（切换模式 Snapshot 的 `BUG_real_id_snapshot_omits_cancelled_deferred_batches` 于 2026-11-30 随可写模式一起退役） |
| `BUG_invalid_negative_id_cannot_alias_a_live_placeholder_by_sequence` | deferred 帧已有 `Entity(-1, seq)` 时，id < -1、Version 恰好等于 seq 的非法句柄曾命中同一 batch，Set 能改写该实体，Destroy 能绕过非法 shape 守卫取消创建 | `DeferredIndex` 要求 Id == -1；异常负 id 的组件命令按失效实体过滤，Destroy 走原有的消费前拒绝路径。`444a4f2` 反例值从 42 被改成 99 |
| P0#5：显式 Entity endpoint 绕过 mandatory wire guard（层级子路径退役，Destroy shape 守卫保留） | 零语义校验后，AddChild/RemoveChild 的未知 placeholder 会被 Snapshot 写成 `FrameDelta.Validate()` 拒绝的 wire；Submit 先 detach child 再因 placeholder parent 抛错，留下 hierarchy 部分修改。Destroy 的 `Entity(-1,-1)`、id<-1、real version≤0 也会产出结构无效 delta | 将帧 flag 扩为 `MayNeedEntityReferencePreflight`；AddChild/RemoveChild 与 Destroy record 对 placeholder/非法 shape 置位，统一 `PreflightEntityReferences()` 在 allocator/World/target/worker 前验证 final hierarchy endpoint、destroy shape、embedded refs/layout。`BUG_hierarchy_placeholder_is_rejected_before_submit_mutates_existing_relation`、`BUG_snapshot_rejects_unknown_hierarchy_placeholder_before_returning_delta`、`BUG_snapshot_rejects_unknown_hierarchy_child_placeholder`（前三个随层级于 2026-11-30 退役）、`BUG_snapshot_rejects_invalid_explicit_entity_shapes` 锁定 |
| ~~`BUG_real_id_budget_rejects_before_deferred_resolution`~~（**已退役**：2026-11-30 整帧预算预检随 async 删除。real-id stream 录制时即拿到真实 id，placeholder stream 的 Snapshot 不解析 deferred 实体，"先 resolve 再超预算"不可表示；超预算由写出期逐 op 检查拒绝且不动 World，见 `BUG_snapshot_paths_reject_MaxFrameBytes_without_world_mutation_and_leave_target_empty`） | real-id Snapshot/async 在 `ResolveDeferredCreates()` 前用 placeholder 的短 wire width 做“精确”预算；帧可先通过 preflight，resolve 消耗 source allocator，随后 worker writer 因真实 id varint 更宽而超 `MaxFrameBytes`。实测失败后 5000 个 deferred entity 已落进 World（18423→23423） | real-id budget 对尚未解析的 pending Reserve/Create 与 hierarchy parent/child endpoint 按合法 Entity 最大 wire width（5B id + 5B version）计费；仍在 resolve/free-list/worker/target/World mutation 前拒绝。边界回归用 3-byte real ids + 精确 filler 锁定 allocator/checksum 零变化，并单测 11/12/11/21B endpoint 计费 |
| `BUG_high_component_id_placeholder_scan_preserves_last_wins` | `RejectBatchEmbeddedPlaceholders` 只对 component id `<512` 调 512-bit `IsSeen`；id≥512 时会扫描同类型全部历史值。旧的 superseded 值若引用 cancelled placeholder，Validate/Submit 会错误拒绝，而 materialize/emit 的 `DeduplicateBatchChain` 有 high-id fallback、只消费最新值 | 抽出 `HasNewerEffectiveComponentType` 作为所有 pending head-first consumer 的唯一 high-id 线性 fallback，scanner 与 `DeduplicateBatchChain` 共用。2026-11-30 起扫描器本身就是 `DeduplicateBatchChain → GetOffsets → RejectEmbeddedPlaceholders`，`IsSeen` 与 `_scanFieldKind` 已删除，漂移源头消失。2026-11-30 第二轮起 pending 组件在录制时折叠，链上每类型一个节点，`DeduplicateBatchChain`/`HasNewerEffectiveComponentType` 删除，扫描器直接遍历链，high id 不再需要 fallback。回归在禁并行 collection 中动态填充 shared registry 到 512 后验证 |
| `BUG_Validate_does_not_reorder_cancelled_batch_free_list` | `Validate()` 把 `AlignCancelledBatchFreeListOrder()` 当作“纯校验阶段”执行；real-id pending 按反向顺序取消后，Validate 会重排 World free list。随后 `Clear()` 丢弃 frame 仍永久改变下一次 Create 的 id，且 `CanonicalChecksum` 在 Validate 前后变化，违背无 World 副作用契约 | 从 `Validate()` 移除 allocator realignment；Submit（当时还有 async handoff，2026-11-30 删除）仍在 consume 的确定性时机自行对齐。回归比较 Validate+Clear 与直接 Clear 的 checksum/下一 Entity 完全一致 |
| LayoutKind.Auto：**非静默**（源端 Archetype 构造 `ThrowIfManagedComponent` 已兜底），仅错误类型/时机变化 | `BUG_auto_layout_record_does_not_throw_but_submit_rejects_before_mutation` | consume 扫描器 `GetOffsets` 先于 archetype 构造抛 `InvalidOperationException`（消息含 "LayoutKind.Auto"），恢复 T2 前异常类型契约 |
| ~~P2-2：async target 覆写（契约变更，非 bug）~~（**已退役**：2026-11-30 API 删除；`SnapshotInto` 现合同：超预算 target 变空，其他拒绝 target 不变） | `SubmitAndSnapshotIntoAsync` 失败时 target 可能已 Clear/部分写入（旧 "target remains unchanged" 承诺过强） | 撤销承诺，文档化 "target 内容未定义"；迁移后的 `BUG_async_into_preflights_invalid_component_before_worker_handoff`（target NotEqual 断言）锁定 |

**契约测试索引（新增，2026-08-06）**：`Contract_*` 10 个（含 last-wins 不误杀、deferred 合法流放行、Remove-only 豁免、Validate 幂等/原子；占位符原子拒绝由已恢复的 8 个 `BUG_*` 锁定）+ `SubmitReplayParity` 1 个 + 9 个 BUG_ 测试迁移为双断言（Validate 原子拒绝 + Submit 部分应用/apply 期抛）。P0#3（Clone raw 导入）由 5 个新增 `BUG_*clone*` 测试锁定；P0#4 由 async real-id cancellation 收敛测试锁定（该测试 2026-11-30 随 async 删除）。

> 与旧机制的关系：08-05 段的 record 探测（`MayContainPlaceholder` + 帧级 flag）已被 **`FieldKinds<T>` 泛型静态探测**取代（同 flag 扫描器架构，探测判定从 offsets 数组查表改为 per-type static readonly 1 读）；"Submit 隐式 4 项 preflight"（2026-07-25 前）已失效——语义校验抽为 `Validate()`，Submit 默认零语义校验（存在性违规 apply 期抛 + 部分应用）。性能数据见 `kb-hero-pipeline-regression.md`。

### 2026-08-05 placeholder preflight 优化审阅

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_nested_entity_record_resolves_real_entity_and_submits` / `BUG_nested_entity_pending_batch_resolves_placeholder_at_submit` / `BUG_auto_layout_record_does_not_throw_but_submit_rejects_before_mutation` | 旧版本 record-time probing 与 consume-time layout判定时机不一致：nested Entity 曾被错误当作不可解析，Auto layout 也可能在写入后才暴露；这不是 nested Entity 的天然非法性 | 探测改为帧级单调 flag；5.2 `EntityFieldResolver` 递归发现 nested/InlineArray offsets，source 与 Replay 共用；仅 Entity-bearing Auto 或真正无法解析的布局在 mutation 前抛错 |
| `Remove_only_missing_auto_layout_component_is_applied_without_layout_scan`（契约，非 BUG）/ `BUG_Remove_only_missing_auto_layout_component_is_not_affected_by_unrelated_placeholder_frame` / `BUG_Empty_remove_only_auto_layout_store_does_not_poison_later_deferred_frame` | store `PreflightEmbeddedPlaceholders`/`ReplacePlaceholders` 在跳过 `KindRemove` 前无条件 `GetOffsets`；Remove-only/空 store 会被同帧无关 placeholder（flag=1 全量 preflight）或任意 deferred Create（`ReplacePlaceholders`）拖累而抛错，且后者发生在 allocator mutation 之后 | 两方法延迟到首个 payload entry 才取 offsets；Remove-only/空 store 永不做布局扫描。Remove 无 payload 不扫描是有意契约变更 |

### 2026-07-25 发布前审阅

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_ChangeWatch_explicit_filter_requires_watched_component` / `BUG_projected_ChangeWatch_explicit_filter_requires_watched_component` | 当时两个 `World.Watch<TComponent...>(explicitQuery)` 重载（2026-11-30 起只剩 `Watch<TComponent, TValue, THandler>`，两测试都作用于它）原样保存显式 filter；当 filter 匹配不含被观察组件的 archetype 时，Snapshot 无条件 `GetSpan<TComponent>()` 并抛异常 | 显式 filter 统一追加 `With<TComponent>()`；额外约束保留，Watch 扫描的每个 archetype 都保证含目标列 |
| `BUG_AddChildFromSnapshot_rejects_cycle_consistently_in_Debug`（退役层级测试） | `AddChildRestored` 在共享的无条件 `ValidateAddChild` 前重复执行 `Debug.Assert`；同一非法循环在 Release 抛契约异常，Debug 却先变成 testhost `DebugAssertException`，导致 Debug 全量门禁失败 | 删除重复 assert 与其私有遍历；restore 和普通 AddChild 统一由 `AddChildCore` 的 Release 常开验证拒绝循环 |
| `BUG_reused_larger_rollback_snapshot_does_not_restore_stale_hierarchy_tail`（退役层级测试；非层级 lease/逻辑长度不变量仍独立适用） | 较大的 pooled `WorldStateSnapshot` 被复用于较小 hierarchy 时只覆写前缀，Restore 却按 backing-array 长度复制；旧 parent/child 尾数据可附着到之后复用的同 ID/version 实体 | snapshot 单独保存 capture 时的 hierarchy entity capacity；Restore 只复制该逻辑长度，不能把池化数组 capacity 当有效状态长度 |
| `BUG_recycled_snapshot_reference_is_not_reactivated_after_pool_reuse` | public snapshot class 自身被池复用；旧变量与新 capture 指向同一对象，`_isRecycled` 被重新置 false 后旧引用可消费新 snapshot，违背单次 lease 契约 | 池只保存 internal payload；公开 `WorldStateSnapshot` 改为 payload+generation 的 readonly value lease。旧 generation 即使 payload 复用也保持 recycled，且不牺牲稳态零 GC |
| `BUG_rolling_snapshot_window_discards_old_payloads_without_allocation` | 多帧 ring 覆盖未 Restore 的 snapshot 时没有 release 入口；payload 永不回池，文档声称的 rolling-window steady-state zero GC 不成立 | value lease 实现幂等 `IDisposable`；淘汰 checkpoint 时只回收 payload、不恢复 World。Restore 与 Dispose 共享单一 recycle helper |
| `BUG_hierarchy_overlay_applies_final_acyclic_reparenting_without_transient_cycle`（退役层级测试） | preflight 接受最终无环 overlay，但 Submit/Replay 按 child id 直接 Add；父子方向反转时旧边尚未解除，`World.AddChild` 观察到瞬时 cycle 并抛错 | Submit 先 detach 全部有效 intent 的 child，再安装 Add；delta 同样先 emit RemoveChild phase、再 emit AddChild phase，保持两路收敛 |
| `Snapshot_load_rejects_invalid_initial_archetype_capacity`（原 `Snapshot_load_rejects_invalid_chunk_capacity`） | 不可信 v5 header 可声明 `int.MaxValue` 的 initial archetype capacity（原称 chunk capacity）；若只检查正数，构造 World/archetype 时会尝试巨量分配 | World 构造与 Snapshot Load 共享 `World.MaxInitialArchetypeCapacity`（2^20，原 `MaxChunkCapacity`）上限；完整 dry validation 在创建 World/archetype 前拒绝。v3/v4 已由 6.0 删除，不再保留旧格式 witness |
| `Snapshot_load_rejects_unsupported_schema_types_as_invalid_data` | Snapshot schema 若接受 `LayoutKind.Auto`/managed/class shape 并先注册，随后 storage/codec 才拒绝，会污染进程级 registry | v5 Load 在 registry 注册/World 构建前构建并核对字段 plan，以 `InvalidDataException` 拒绝 unsupported shape |
| `BUG_Snapshot_rejects_more_than_MaxOpsPerFrame_before_writing_delta` / `BUG_snapshot_paths_reject_MaxFrameBytes_without_world_mutation_and_leave_target_empty`（原 `..._before_target_or_world_mutation`；2026-11-30 整帧预检删除，改为写出期逐 op 检查，超预算 `SnapshotInto` 让 target 变空，World 与录制帧不变） | 本地 Snapshot/async producer 可生成超过接收侧 `MaxOpsPerFrame`/`MaxFrameBytes` 的 delta；自己的 Validate/Deserialize 随后拒绝；非 deferred 输出还可能先 resolve real id，async 可能先提交 World 再让 worker 失败 | 所有 Add* 写前做完整 op 原子预算检查；所有 producer 在 deferred allocator resolution、target clear、frozen swap/worker 和 World materialize 前做整帧预算 preflight。常规帧用保守 upper bound O(store 数) 快速放行，近边界才精确扫描 |
| `BUG_Submit_rejects_cancelled_embedded_placeholder_before_allocator_mutation` / `BUG_Snapshot_rejects_cancelled_embedded_placeholder_before_returning_delta` / `BUG_SnapshotInto_rejects_cancelled_embedded_placeholder_before_clearing_target` / ~~`BUG_async_snapshot_rejects_cancelled_embedded_placeholder_before_handoff`~~（2026-11-30 随 async 删除） | 有效 component Entity 字段仍引用同帧已取消 placeholder 时，Snapshot 返回自身 Validate 拒绝的 delta；Submit/async 先 reserve real id 再在 resolve 中失败，改变 allocator version，Into 还可能先动 target | pending 最终值与 existing store 在 resolve/target clear/worker/allocator 前统一 preflight placeholder lifecycle；四个生产/提交入口共用检查，失败不消费 id、不改 target、不 handoff |
| `BUG_cancelled_placeholder_in_superseded_pending_value_is_ignored` | pending 多次 Set 同类型时，旧值已被 last-wins 折叠淘汰，但 placeholder resolver 仍扫描所有非 Remove bytes；旧值引用 cancelled placeholder 会错误拒绝本应有效的最终状态 | preflight 与 resolve 都复用 `DeduplicateBatchChain`，只观察 emit/materialize 实际消费的 effective component values。2026-11-30 起录制期折叠，链上只剩最终值，去重函数删除，回归仍在 |
| ~~`BUG_SnapshotInto_null_target_throws_before_resolving_deferred_entities`~~（**已退役**：2026-11-30 real-id 模式的 `SnapshotInto` 不再解析 deferred 实体，witness 不可表示，测试删除） | `SnapshotInto(null)` 在 null dereference 前先解析 deferred placeholder 并 reserve real id，使参数错误改变 World allocator | 入口首句 `ArgumentNullException.ThrowIfNull(target)` 仍保留，任何 consume 前拒绝 |
| `Snapshot_load_rejects_non_positive_slot_version` | slot version 若只在 live row/free entry 上检查，既非 live 又非 free 的 reserved slot 可携带 0/负版本并被 Load 接受 | v5 dry validation 读取 slot version table 时要求每个已存在 slot 的 version 都为正；三态后续校验不再遗漏 reserved |
| ~~`BUG_parallel_first_chunked_entity_cache_read_publishes_complete_storage`~~（**已退役**：2026-11-30 wave 2 删除平坦实体缓存，witness 不可表示；普通回归 `ArchetypeTests.Parallel_readers_see_complete_chunked_entity_storage` 让 8 个并行读者按 chunk 读 262 144 行的 chunked 原型，没有共享派生状态需要发布，见 `kb-chunk-storage.md`） | chunked archetype 的多个并行 reader 可同时在共享 flat cache 字段上执行“赋新数组→逐 segment 填充→写 generation”；后发布的空/半填充数组可能被另一 builder 返回 | miss 以按需私有锁串行重建并 double-check，完整填充后用 volatile generation 发布；flat/hit 热路径不加锁。同族扫描将 ordered entity sort 的完整 snapshot 改为 volatile read/write 发布，其余命中均是单线程 writer cache 或已有锁/immutable snapshot |
| `BUG_Get_rejects_destination_that_aliases_component_storage` | `ComponentBucketQuery<Entity>.Get` 可把查询 key 列自身的可写 span 当 destination；首个匹配写回实体 handle 后会改坏后续 key，并使“读”查询静默修改 World | 写入前按 byte range 预检所有 key-component chunk；任何重叠都以 `ArgumentException` fail-fast，非重叠路径仍直接写 caller span |

### 2026-07-22 全面审阅

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_key_capacity_lookup_missing_key_returns_empty_span`（原 `BUG_full_lookup_missing_key_returns_empty_span`） | `FrameLookup.FindSlot` 在开放寻址表恰好占满时查找不存在 key，没有空 stamp 可终止，进入无限循环 | 当时：探测回到起点时返回未命中。2026-11-30 起根因消除：key 表负载 ≤ 0.5，满载状态不可表示，回绕守卫已删除，探测必然遇到空槽 |
| `BUG_generation_wrap_does_not_make_empty_slots_look_occupied` | `FrameLookup.Clear` 的 generation 回绕为 0 后与零初始化 stamp 混淆，非默认 key 的首次插入无限探测 | generation 命中 0 时清空 stamp 并从 1 重新开始 |
| `BUG_Describe_stale_handle_does_not_report_recycled_entity_as_alive` | `EntityDump.Describe` 只检查 slot occupied；ID 复用后会把 stale handle 报告成新实体且读取新组件 | alive 判定同时校验输入 handle version |
| `BUG_ValidationResult_keeps_its_issues_after_later_validation` | `ValidationResult.Issues` 包装 `WorldValidator` 的 ThreadStatic 复用 List；下一次 Validate 会清空并改写旧结果 | 构造结果时复制 issue 数组，结果与 scratch 生命周期解耦。2026-11-30 起 witness 改为损坏的 free list（`FreeIds[0]=99`）+ 随后验证一个干净 World（pending reservation 不再是 issue） |
| `BUG_WorldValidator_detects_missing_forward_hierarchy_link` / `BUG_WorldValidator_detects_forward_hierarchy_link_to_wrong_parent` / `BUG_WorldValidator_detects_cyclic_child_slot_chain`（退役层级诊断测试） | validator 从 child→parent 反向表枚举后又调用同一反向表的 `TryGetParent`，所谓双向检查是同源自证；缺失/错误 forward link 及 child-slot 环仍报告 valid | 先扫描 forward list 建 live relation set，再用独立 reverse 表交叉验证；重复、越界、环明确报错，bulk Clear 留下的 stale-version entry 仍忽略 |
| `BUG_WorldValidator_detects_record_to_archetype_row_mismatch` | occupied record 只验证 row 范围和 record 间不碰撞；两个 record 交换 row 后仍可通过，archetype row 也未回查 record | 同时验证 record→row 中的完整 Entity handle，以及每个 archetype row→record 的 version/archetype/row 映射；2026-11-30 起报 `ValidationCode.RecordRowMismatch` |
| `BUG_WorldValidator_detects_out_of_range_free_list_entry` / `BUG_WorldValidator_detects_invalid_free_slot_version` | free-list 校验只看“若 ID 在范围内则不能 occupied”和 duplicate；越界 ID、非正/不匹配 version 可在计数碰巧相等时报告 valid | 每个 free entry 必须对应范围内的 unoccupied record 且 version 正数并完全相等；2026-11-30 起分别报 `FreeListOutOfRange` / `FreeListInvalidVersion` |
| `BUG_WorldValidator_reports_duplicate_free_id`（原 `..._classifies_duplicate_free_id_as_error`） | 同一 ID 出现两次会被 allocator 重复发放，属于确定性结构损坏，却被标成 Warning | 当时：`FreeListDuplicate` 提升为 Error。2026-11-30 起 Severity/Category 删除，每个违规不变量一个 code，所有 issue 都使 `IsValid=false` |
| `BUG_WorldValidator_detects_reserved_count_mismatch` | slot − occupied − free 只被当作“可能有 pending”的 Warning，未与真实 `_reservedCount` 对照；reservation 计数损坏无法定位 | 暴露 internal 只读计数给 Diagnostics；派生值不等于真实值时报 `ReservedCountMismatch`。2026-11-30 起合法 pending reservation 不再产生任何 issue（`Pending_reservations_are_legal_state`），推翻原"一致且大于 0 时报 Warning" |
| `BUG_key_capacity_lookup_accepts_additional_rows_for_existing_key`（原 `BUG_full_lookup_accepts_additional_rows_for_existing_key`） | `FindOrCreateSlot` 在 `distinctKeys >= _capacity` 时立即返回 -1，即使 key 已存在（开放寻址表满但 key 已在） | 先匹配 existing key，再判断能否新建。2026-11-30 起新 key 只在"遇到空槽且 distinctKeys ≥ slots/2"时被拒，已存在的 key 总被接受；`_capacity` 字段与满表状态都已不存在 |
| `BUG_ensure_capacity_preserves_built_lookup` | `EnsureCapacity` 仅 `Array.Resize` 扩 table，没有 rehash live entries，扩后 indexer 返回错误位置 | 新局部 arrays 完整 rehash 后发布；异常保持旧结果 |
| `BUG_stateful_struct_selector_uses_same_initial_state_for_both_passes` | `TryBuild` 两遍共用同一 `selector` 参数；可变 struct 的 `Select` 在第一遍中 mutate 自身，第二遍从不同状态开始导致找不到 key | 每遍独立拷贝原始 selector（`countSelector`/`scatterSelector`）；第二遍 slot<0 时抛明确 `InvalidOperationException`，外层 catch 后 `Clear` |
| `BUG_failed_build_does_not_expose_partial_lookup` | `TryBuild` 中 `selector.Select`/`GetHashCode`/`Equals` 抛异常后，可能留下部分或旧的 lookup 数据 | `TryBuild` 用 `try/catch` 包裹 core，异常时 `Clear()` 后 `throw` |
| `BUG_constructor_rejects_invalid_capacity` / `BUG_EnsureCapacity_rejects_invalid_capacity` | 构造和 `EnsureCapacity` 未验证负数和超过 `MaxCapacity`（2^30）；`CeilPow2` 对大输入溢出 | 行容量限制在 0..`MaxCapacity`；key 容量（2026-11-30 起表示不同 key 数，表为 `CeilPow2(2n)`）限制在 0..`MaxCapacity/2`。`Build` 先按匹配行数预分配行，只倍增 key 表（到 `MaxCapacity` 槽即 `ThrowBuildFailed`） |
| `BUG_Destroy_small_aliasing_entity_span_consumes_original_handles` | 小批量 `Destroy(ReadOnlySpan<Entity>)` 逐个 swap-remove；输入若直接别名 `ChunkView.GetEntities()`，尚未读取的 handle 会被覆写或清零 | ≤8 个实体先 stackalloc 快照输入，再开始结构变更；大批量路径本就先完整收集后删除 |
| `BUG_Create_duplicate_component_types_throws_before_world_mutation` | 直接 `World.Create<T1,T2,...>` 传入重复组件类型时 `Signature` 静默去重，随后同一列被写两次并返回少于声明数量的组件集合 | arity 2..16 的 cache-miss 路径统一比较 normalized signature count；重复类型在分配 entity 前 fast-fail |
| `BUG_ChangeWatch_reentrant_Diff_throws_and_recovers` / `BUG_TransitionWatch_reentrant_Diff_throws_and_recovers` | handler 对同一个 watch 嵌套 Diff 会覆写外层复用 buffer/成员状态，导致重复或错误 callback | 当时三种（2026-11-30 起两种）watch 的 Snapshot/Diff 统一增加实例级重入 guard，并用 `finally` 保证异常后恢复；不同 watch 仍可组合 |
| `BUG_failed_projected_Snapshot_invalidates_partial_baseline_and_recovers` | projected `Snapshot` 的 `Project` 中途抛异常后，`_hasSnapshot` 仍保留 true，后续 Diff 会读取已清理/半写的 baseline | Snapshot 开始收集前 invalidate baseline；只有完整成功才发布，异常后必须重新 Snapshot，operation guard 可恢复 |
| `Snapshot_load_rejects_duplicate_archetype_signature` | 不可信 snapshot 可声明两个归一化后相同的 archetype signature；Load 会静默合并，无法精确重建 payload 声明的 world 结构，重存也不再规范等价 | dry-validate 以 schema index 构造归一化 signature 并全局去重，在注册 schema 或构建 World 前拒绝重复 |
| `Snapshot_load_rejects_truncated_large_slot_table_before_allocation` | header 可声明数百万 slot、body 却不含 version table；Load 先分配 `int[slotCount]` 再读，几十字节输入可诱发数十 MB 至约 1GB 分配 | 在分配前用 long 计算 version table 字节数并与剩余 body 比较；截断输入直接 `InvalidDataException` |
| `BUG_snapshot_round_trip_preserves_reserved_entity_count` / `BUG_clone_preserves_reserved_entity_count` | World 含 CommandStream 预留但未 materialize 的 slot 时，Load/Clone 复制 records/free list 却把 `_reservedCount` 留为 0，导致 `EntityCount` 把 reservation 误报为活实体 | 所有重建路径从 slot count − free count − occupied count 统一推导 reservation；Reset 先清旧计数 |
| ~~`BUG_Replay_existing_reservation_does_not_double_count_reserved_entity`~~（**合同已反转**，2026-11-30 `c7bfabe`：被 `Contract_real_id_self_replay_is_rejected_before_any_mutation` 取代，见本页 2026-11-30 条） | source 对自己的 real-id `Snapshot` 直接 Replay 时，目标 slot 已由 producer 预留；Replay 仍重复增加 `_reservedCount`，materialize 后 alive entity 的 `EntityCount` 变为 0 | 当时：已预留的同一 handle 复用现有计数。现在：该流程本身被拒绝——已预留的 slot 不被 `EnsureReplayReservation` 接受，在任何 mutation 前抛错。**不要把这个拒绝当作回归** |
| `BUG_Replay_reservation_mismatch_does_not_consume_entity_id` / `BUG_Replay_stale_reservation_mismatch_does_not_consume_free_slot` | target allocator 与 real-id delta 不兼容时，Replay 先调用普通 reserve 消耗无关 fresh ID 或 stale-version free slot，再发现 handle 不匹配并抛错 | `EnsureReplayReservation` 只接受 version 匹配的 free-list slot 或紧邻 fresh slot（`Id == slotCount && Version == 1`）；其他状态（含 target 上已预留的 slot）在 allocator mutation 前 fail-fast |
| `BUG_Validate_rejects_unterminated_reservation` | `FrameDelta.Validate` 接受只有 Reserve、没有 Create/Release 的 delta；Replay 后留下无 owner 的永久 reservation | Validate 结束时要求 reserved set 为空 |
| `BUG_Validate_rejects_placeholder_use_before_create` | 历史实现中，placeholder 已 Reserve 但尚未 Create 时被 Add/Set/层级/Destroy 使用，Validate 仍通过；Replay 在 reservation 落地后失败。层级子路径现已退役，其他目标生命周期检查仍适用 | Validate 对所有操作 endpoint 检查 lifecycle state；existing real entity 仍可直接操作 |
| `BUG_Validate_rejects_unknown_remove_component_type` | Remove 是唯一未验证 component registry 的 component op，未知 type id 可绕过 Validate | Remove 与 Create/Add/Set 统一拒绝未注册 type id |
| `BUG_Validate_rejects_zero_version_real_entity` | primary/当时的 parent endpoint real entity 的 version=0 不属于有效运行时 handle，却被 Validate 当作合法 shape；parent 子路径现已退役 | placeholder 允许 seq=0；real entity version 必须为正 |
| `BUG_Validate_rejects_unreserved_embedded_placeholder` | Create/Add/Set payload 的 Entity 字段可引用从未 Reserve 的 placeholder；Validate 通过后 Replay 会在已 materialize owner 后失败 | dry validation 按注册 type 的 Entity field offset 扫 payload，placeholder 必须已有前置 Reserve |
| `BUG_nested_ForEachChunkParallel_does_not_overwrite_outer_partitions` | 外层并行 query 捕获调用线程的 ThreadStatic partition buffer；同线程 callback 嵌套另一个并行 query 会覆写该 buffer，使外层后续 worker 处理内层 World 的 chunk | 活动调用独占状态和分区，重入不得覆写；2026-10-10 保留该 witness，并由 `ParallelQueryRunner` 的可复用嵌套 lease 取代每次新建 fallback 数组。当前完成/复用边界见 `kb-parallel-query.md` |
| `BUG_hash_properties_do_not_expose_mutable_result_storage` / `BUG_hash_dictionaries_do_not_expose_mutable_result_storage` | `WorldDigestResult` 虽是 readonly struct，但公开 getter 直接返回内部 `byte[]`；`ReadOnlyDictionary` 也不保护 value array，调用方可改坏已返回结果 | 保持公共 `byte[]` API，所有 hash getter 返回 defensive copy，字典 getter 返回 value 深复制的只读快照 |
| `BUG_ComponentInfo_raw_bytes_do_not_expose_mutable_report_storage` | `ComponentInfo.RawBytes` 直接暴露报告内部数组，违背 Diagnostics“输出不可变”契约 | 私有持有原始 bytes，getter 返回 defensive copy；`EntityReport.ToString` 每组件只取一次副本。2026-11-30 起 `RawBytes` 为非可空 `byte[]`，`SizeBytes => RawBytes.Length` |

### 2026-07-15 quality hardening

| 回归测试 | 位置 / witness | 修复边界 |
|---|---|---|
| `BUG_single_byte_archetype_grows_past_initial_capacity`（原 `BUG_single_byte_archetype_promotes_past_chunk_capacity`） | `Archetype.Storage` 单字节列翻倍时 `int` 乘法溢出，可能越过 segment capacity | checked/long 容量预算；超过 flat 上限时 promotion，提交字段前先完成可能抛错的准备 |
| `BUG_bool_archetype_grows_past_initial_capacity`（原 `BUG_bool_archetype_promotes_past_chunk_capacity`） | `bool` 列同族溢出 | 同上 |
| `BUG_single_byte_tag_archetype_grows_past_initial_capacity`（原 `BUG_single_byte_tag_archetype_promotes_past_chunk_capacity`） | 多个单字节列同族溢出 | 同上 |
| `BUG_submit_preflights_invalid_add_before_materializing_pending` | strict Add 到 Apply 才失败，pending 已 materialize | allocator/materialize 前模拟 component presence |
| `BUG_submit_preflights_invalid_set_before_materializing_pending` | strict Set 到 Apply 才失败 | 同上 |
| `BUG_submit_preflights_repeated_add_before_any_world_mutation` | 同 store 重复 Add 在中途失败 | preflight 按录制顺序更新虚拟 presence |
| `BUG_set_preflight_row_cache_is_disabled_when_any_store_is_structural` | 一个 store 迁移实体后，另一 store 使用旧 row cache | 任一 component store 结构化时全局禁用 Set row cache |
| `BUG_submit_preflights_hierarchy_overlay_cycle_before_world_mutation`（退役层级测试） | final hierarchy overlay 形成 cycle，较早操作已落地 | materialize/apply 前验证最终 parent overlay |
| `BUG_submit_preflights_hierarchy_cycle_through_existing_parent_chain`（退役层级测试） | overlay 与当前 World parent chain 合成 cycle | 同上 |
| `BUG_submit_preflights_deferred_hierarchy_cycle_before_reserving_ids`（退役层级测试） | deferred placeholder cycle 在 real-id reserve 后才失败 | placeholder 阶段直接验证 overlay |
| `BUG_Snapshot_then_Submit_invalid_component_frame_applies_partially_and_stream_recovers`（原 `BUG_async_submit_preflights_invalid_component_before_worker_handoff`，2026-11-30 async 删除后改为同步路径，保留"失败后下一帧可正常 Snapshot+Submit"断言） | async API 在契约失败前 swap/start worker | active state 上先 preflight，后 handoff；立即登记 frozen/task ownership |
| ~~`BUG_async_into_preflights_invalid_component_before_worker_handoff`~~（**已退役**：2026-11-30 随 async 删除） | preflight 失败仍可能改写复用 target | preflight 通过前不启动 target writer |
| `BUG_debug_structural_scope_recovers_after_exception` | Debug `BeginStructChange/EndStructChange` 异常后计数残留 | 原为 Debug `try/finally` 配对；2026-12-05 起 scope 只包住不会抛的部分（`MoveEntity` 目标行建好之后、`DestroySingle` 的 `EnsureFreeIdCapacity` 之后、`CreateInArchetype` 的 `AcquireEntityId` 之后），四处 `#if DEBUG try/finally` 与 `DestroyAliveEntity` 删除；两个方法是 `[Conditional("DEBUG")]`，Release 无 IL 差异 |
| `BUG_stale_existing_entity_set_is_skipped_so_submit_matches_replay` | liveness 后移后 stale-only store 已被 prune，但旧 dirty flag 仍让 `Submit()` 错报已执行工作 | `PruneStaleCommands` 同步返回剩余命令状态；record 时 stale、consume 前 stale 与 async 路径均断言无残余工作 |

consume-time liveness 由 `BUG_stale_*` 与 delayed stale 回归共同守卫（async 版 `SubmitAndSnapshotAsync_skips_existing_entity_commands_that_become_stale_before_consume` 2026-11-30 删除，与 `BUG_existing_entity_that_becomes_stale_before_consume_is_skipped_so_submit_matches_replay` 重复）（旧名 `Existing_entity_component_liveness_is_decided_when_the_stream_is_consumed` 已不存在，勿引用）：record 时不读 World，consume 时按完整 `(Id, Version)` 统一 prune；stale/ID-reuse 安全与 stale-only 返回值同属这些契约测试。

### 仍在当前代码中生效的历史修复

| 索引 / 回归 | 原缺陷 | 当前修复边界 |
|---|---|---|
| EntityFieldResolver unresolved placeholder tests | OOB/unmapped placeholder 被静默留在组件字段 | `ResolveInPlace` fail-fast，错误含 sequence |
| `MaskBuilder_TrySet_rejects_ids_512_and_above` / `MaskBuilder_TrySet_accepts_ids_448_to_511` / `MaskBuilder_TrySet_detects_already_set_at_boundaries`（原 `TrySetBit_*`） | id ≥512 被 C# shift mask 别名到 lane 7 | 显式 `<512` guard；2026-11-30 起 `ComponentMask.MaskBuilder.TrySet` 是唯一的 512-bit 集合实现（删除 `CommandStream.TrySetBit/TrySetBitInLane` 与 `MaskBuilder.BitsSet`）。2026-12-05 `TrySet/TrySetInLane` 删除（唯一调用方 `DeduplicateBatchChain` 已于 11-30 删除），这三个测试随之删除；同类别名由 `MaskBuilder_setting_high_id_does_not_alias_into_b7` 守 `SetBit` |
| `Snapshot_load_rejects_*`、schema import tests | schema/payload 无界读取、重复/非法 type、验证后期污染 registry | `ComponentSchemaCodec` 有界解析（2026-11-30 起用 BCL `Read/Write7BitEncodedInt`，字节不变，畸形/负长度映射为 `InvalidDataException`）；Load 全量 dry-validate 后再注册/构建，字段 plan 是唯一准入门。`ComponentSchema.Export/Import` 按所有者决定保留 |
| **B17** `BUG_pending_clone_copies_from_resized_batch_buffer` | `Array.Resize` 后继续写旧 BatchBuf 引用（`CommandStream.CopyComponentsFromBatch`；INDEX/soak 所称 B7-B17 的末项，2026-07-11 修复） | reserve 后重新读取当前 buffer |
| ~~`CreateMany_duplicate_component_types_throws`~~（2026-11-30 随 `CreateMany` 删除而退役） | bulk path 重复类型破坏 last-wins | 无此 API；direct `World.Create` 的重复类型由 `BUG_Create_duplicate_component_types_throws_before_world_mutation` 守卫 |

### soak 发现的 Submit/Replay 分歧（B1-B6）

| # | 结论 | 当前防线 |
|---|---|---|
| B1/B4 | 历史内部 raw/typed Add 处理不同，Clone+Add 可分叉 | 当前 public/CommandStream Add 均为 strict Add；preflight 与 Replay 契约测试守卫，不再把“Add 已存在=覆盖”当公共语义 |
| B2 | cancelled pending batch 清理遗漏 reservation | Clear/consume 释放 reservation 的回归测试 |
| B3（退役层级能力） | hierarchy Apply 与 emit 迭代顺序不同 | 当时统一排序；当前无该 comparer/overlay 路径 |
| B5 | replay free-list 任意位置 swap-remove 改变 survivor 顺序 | 指定 reservation 的 free-list removal 保序 |
| B6 | record-time cancel push 顺序与 wire Release 顺序不同 | `AlignCancelledBatchFreeListOrder()` 按 batch 顺序重排 |

### 已删除子系统的历史 bug（B7-B16）

B7-B16 属于旧 `ChangeQuery` / `Track().Capture().Previous()` / shared tracker 路径。该 API 和相关 registry/dispatch 文件已删除，当前 Watch 是独立 `Snapshot(World)` → `Diff(World)` pull 模型。这些条目不再作为当前代码的审阅依据；当前覆盖看 `UserApi/ChangeWatchTests`、`UserApi/TransitionWatchTests`（2026-11-30 由 `WatchApiTests`/`WatchProjectedTests`/`ChangeQuery*Tests`/`ChangeTracking*Tests` 合并）、`ChangeTrackingSnapshotTests` 与 `CrossFeatureParityTests`。

### 2026-07-19 Query 顺序升级为签名排序

| 回归测试 | 问题 | 修复 |
|---------|------|------|
| `Query_iterates_archetypes_in_signature_order` / `Save_load_omits_empty_archetypes_without_changing_query_order`（原 `Save_load_preserves_archetype_signature_order` 已不存在） | archetype 创建历史会让逻辑等价 World 的 query 顺序分叉 | `_archetypeSnapshot` 排序插入，消除创建历史依赖；2026-10-06 又将排序键从运行时 ID 换为稳定类型身份集合，以消除跨 World 注册顺序依赖 |
| `Save_load_preserves_empty_archetypes`（**已被 superseded**：现为 `Save_load_omits_empty_archetypes_without_changing_query_order`） | Snapshot 丢弃空 archetype 会改变可观察的 World 结构 | 当时 Save/Load 保留空 archetype。2026-09-28 起 canonical Save 不再写空原型（`Clone` 仍保留）；其担心的 query 顺序依赖已由 2026-07-19 签名排序插入消除 |
| `Clone_preserves_empty_archetypes_and_their_signature_order` | Clone 跳过空 archetype会改变可观察的 World 结构 | Clone 为每个源 archetype 建立目标 archetype，仅对空 archetype 跳过数据拷贝 |

## 已验证安全的模式（非 bug）

按模块分段；新猜想 append 到对应模块段，每行只有 位置 / 猜想 / 结论 / 验证 四个字段（AGENTS.md §6）。

### 存储（Archetype / chunk / 组件注册）

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `Archetype` add/remove destination cache | 新 archetype 创建后 edge cache 需要失效 | 非 bug。source signature 与 component op 唯一决定 destination；signature 不变、archetype 不删除 | 搜索 `_addDestinationCache/_removeDestinationCache` + reset 路径 |
| `Archetype.RemoveAt` chunked | 跨 segment swap-remove 留空洞 | 非 bug。与全局末行 `_count − 1` 交换后 `_count--`；2026-11-30 起段内行数由 `_count` 推出（`GetChunkRowCount`，原 `GetSegmentCount`），错位状态无法表示 | `kb-chunk-storage.md` §3.6；chunked destroy tests + `RollbackState.Perf` chunked peak |
| `Archetype.RemoveAt` dead bytes | ID 复用会读到旧组件值 | 非 bug。`Count` 隔离 dead zone，新实体迁入时全列覆写 | storage tests + validator |
| `CompactRemoveRows` hole-fill（2026-11-30 前 flat 版名 `CompactRemoveRowsFlat`，现为两种模式共用的一条循环） | live prefix 留下 stale source entity | 非 bug。hole 只由 tail suffix survivor 填；最终 dead suffix 按 chunk 清零 | chunked：`ChunkedRowMoveTests.Dense_multi_segment_batch_destroy_fills_chunk0_holes_from_the_last_chunk`（> 8 个 handle、密度 ≥ 1/5，末 chunk 的 survivor 填 chunk 0 的洞，validator + `WorldDiff` + `CanonicalChecksum` 对照逐个 Destroy）。2026-11-30 最终审阅更正：此前引用的 `DestroyMany_multi_segment_partial_archetype_matches_loop_checksum` 只传 5 个 handle，≤ `SmallDestroyThreshold`（8）走逐个 `Destroy`，从未进入本路径 |
| 内部 dynamic archetype 构建 / Snapshot Load | `Signature` 去重也会掩盖重复类型，应像 public `World.Create` 一律抛错 | 非 bug。dynamic set 运算有意 canonicalize；Snapshot payload 在构建前已逐 archetype 拒绝重复 schema index。只有 direct generic Create 声称每个参数都是独立组件 | `GetOrCreateArchetype(ReadOnlySpan<ComponentType>)` / `ValidateArchetypePayload` 代码走读；`BUG_Create_duplicate_component_types_throws_before_world_mutation` |
| `Archetype.RemoveAt(row, records)` / `CompactRemoveRows` | 被 swap 移动的实体需要改写 `record.Archetype` | 非 bug。被移动实体仍在同一原型，只需修 `RowIndex`；`RemoveAt` 自己修并返回被移动实体 | `ArchetypeTests` fuzz 断言 `_records[moved.Id].RowIndex == removeIdx` |
| `ChunkLayoutParityTests` 只比非空 chunk | Clone/Load 后 `GetChunks().Length` 与源不同（源 `[200, 0]` vs 克隆 `[200]`），per-chunk 副作用会分叉 | 非 bug，合同限定为非空 chunk：段从不回收，峰值后缩小留下的空尾 ChunkView 是历史产物，不是 parity 破坏（wave 2 零拷贝晋升后仍如此）；并行分区跳过空 view。需要按 chunk 产生副作用的系统不应依赖空 view 个数 | `354f9ad` 收窄测试头注释；`kb-chunk-storage.md` 架构结论 |
| `ComponentRegistry` 指纹用宿主字节序 `BitConverter` | 跨字节序平台指纹不同 | 非 bug，所有支持目标都是 little-endian | storage 子树审阅 |
| 迁移中目标原型晋升为 chunked | 源行或已解析的列偏移失效 | 非 bug，源行不受影响，`Cell` 每次重读存储模式 | storage 子树审阅走读 |
| `MoveWholeArchetypes` | 只按 id 批量移动会误迁移复用 slot 或提前施加后缀 | 非 bug。每组逐项核对物理行、版本和操作才落地，条件不满足从该组开头转标量 | `WorldAccessTests` 的 slot 复用、重复 Add、乱序尾部和 Replay 对照 |
| `Archetype.CopyRowsAcrossEdge`（2026-12-01 取代 `CopySharedComponentsFrom`：按“多出的一列”逐列拷贝，不再按类型查列；2026-12-02 起每行只解析一次 chunk 基址） | 源/目标列号不总是“跳过一列”的关系，或 flat/chunked 混合时写错行 | 非 bug。两侧列都按签名排序，单组件边上两签名只差一个类型：多出列之前列号相同，之后差 1；`extraColumn` 取自较宽一侧（Add 取目标、Remove 取源）的 `GetComponentIndex`；两行各按自己的存储模式解析一次 chunk 基址（`GetRowChunkData`），每列再加各自的列偏移 | `CopyRowsAcrossEdge_shifts_columns_after_the_extra_one`（flat/chunked 两种）、H5.4 `CopyRowsAcrossEdge_across_flat_and_chunked`、四种模式组合测试 |
| `Archetype.RemoveAt(row, records)` 的 flat/chunked 两半 | wave 2 把冷路径都写成一条 chunk 路径，`RemoveAt` 也应合并 | 非 bug，刻意保留：它是结构 Remove/Destroy 热路径，统一形式每次多一次 shift/mask，热路径规则不许加分支。`CompactRemoveRows`、行拷贝与 cell 引用已统一 | wave 2 `3111d75` 审阅决定；`ArchetypeTests` swap-remove fuzz 与 chunked destroy tests |
| `Archetype` 组件列查找 | 若缓存"上次查询的组件/列"，并发只读查询会互相改写 | 非 bug：查找用 `_columns` 直索引，构造和独占写入的 flat 扩容时由 `IndexColumns` 填充，并发读不改表，没有可变的 last-lookup 缓存。曾用反射钉"`_lastComponentId` 字段不存在"的 `ChunkTests`（`e604ef5` 修并发读之后加的）于 2026-11-30 删除：字段改名后它会空过 | `Archetype.cs` `TryGetComponentIndex`/`GetComponentIndexFast` 走读 |
| 精确尺寸缓冲与存储不走 `ArrayGrowth` | `WorldStateSnapshot` 捕获/恢复缓冲、`_destroyRowMarks`、`FrameDelta`、`FrameLookup` rehash、Archetype 存储与段数组仍各自 resize，是 X49 漏网 | 非 bug，刻意排除：`ArrayGrowth` 只管追加型缓冲；精确尺寸缓冲按需求定长，`FrameDelta` 增长属禁改区（`Reallocate` 已倍增），哈希表 rehash 有自己的负载规则，Archetype 存储的增长形状决定 chunk 布局。`WorldStateSnapshot.GrowDiscarding` 与 ArrayPool 租用的 override 数组只借用 `NextLength` 算长度 | `ArrayGrowth.cs` 类注释；wave 2 lane 报告 |

### World 生命周期与实体记录

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `EntityAccessor` 跨 entity-storage 结构变更复用 | cached `(Archetype,row)` 可能指向被 swap-remove 后占位的其他实体，应由 World structure version 在 Release fail-fast | 非 bug，是 Accessor 的 unchecked borrow 契约；为违约调用增加 World 字段与每次 Get/Has 分支（`Set` 已于 2026-11-30 删除，写入经 `Get` 的 ref）会侵入内核并破坏其跳过 record/version check 的目的 | `EntityAccessor` / `World.Access` XML、`kb-core-ecs.md` 热路径契约、`kb-hardening-roadmap.md` M6“只用文档与 Debug 断言”原则 |
| `Destroy(ReadOnlySpan<Entity>)` 大批量分支 | 输入 span 也可能别名 archetype 存储，删除会覆写尚未读取的 handle | 非 bug。大批量分支在任何 storage mutation 前完整收集目标；已修复的小批量逐个删除分支使用输入快照。Query 无外部 span 输入，现直接清空匹配原型 | `BeginDestroyCollection` → collect loop → `DestroyCollectedEntities` 代码走读；alias/chunked lifecycle 回归 |
| `World.Destroy(ReadOnlySpan<Entity>)` 的 visited/order/group scratch | 层级已删除，收集与去重是否都成了死成本 | 非 bug。显式 span 仍允许 duplicate/stale/dead handle、别名存储及部分 archetype 删除；只有 Query 全选原型路径可绕过这套机制 | 对照 `CollectDestroyTargetIfAlive` / `DestroyCollectedEntities`；`WorldLifecycleTests`、`FreeListAndDestroyScratchTests` 的 Release/Debug 回归通过，含新 Query 不初始化 scratch witness；实现见 `kb-hierarchy-runtime.md` |
| `EntityInfo` / `TryGetAliveRecord`（internal） | 位置查询需要独立于 `EntityRecord` 的类型和一个"只取活 record"的版本 | 冗余表示，**2026-11-30 已合并**。`EntityInfo` 与 `EntityRecord` 字段相同，两个 helper 做同一条 version/location 校验；现只剩 `TryGetLocation(Entity, out EntityRecord)` | 全仓 grep 调用点；src/tests/tools 0 warning 构建 + 全量回归 |
| `World.StructuralChange.MoveEntity` | Add/Remove 迁移需要 try/catch 回滚（失败时撤销目标行） | 非 bug，2026-11-30 删除三处不可达处理器。列号在移动前解析，之后只是新分配行上的算术与 memcpy；EH 区还使 `[AggressiveInlining]` 失效 | `e330941` + 全量 Release/Debug 回归；`First_add_or_remove_caches_the_edge_in_both_directions` |
| `TryTakeFreeId` | reserved 可能保留旧栈位置，误当作 free | 非 bug。除版本和范围还反查 `_freeIds[index] == id` | `FreeListAndDestroyScratchTests`、`FrameDeltaDeterminismTests` |
| `CompactFreeIds` | 混合 Replay 跨洞 pop 再 push 重用旧下标，或中途失败时丢失 survivor | 非 bug。按当前栈长稳定收紧，不在旧首洞处截断；失败走 finally | `RealIdBatchCancelReplayTests` 混合帧、恢复及部分施加用例 |
| 旧版 `World.TryRemoveFromFreeList` 自尾向前扫描 | 扫描方向改变会改变 free-list survivor 顺序（B5） | 非 bug。free-list id 唯一，任一方向命中同一下标，之后仍 shift-not-swap | `FrameDeltaDeterminismTests` 与 free-list 顺序测试 |
| `World._createArchetypeCacheGeneration` / `CommandStream._maskCacheGeneration`（已删除） | CommandStream 的 mask→archetype 缓存需要随 World 原型变化失效 | 非 bug。`World.Reset` 删除后该 generation 只在 Dispose 时写，比较永不触发；原型 append-only，缓存条目不会过期 | `acdb4a5` / `cb144dc` 调用方搜索 + 字段分类测试 |
| `World.NextEntityVersion` XML "必须在任何 mutation 前调用" | `KillEntityRecord` 先 `record = default` 再取新版本，违反文档约束 | 非 bug，XML 过时：方法是 `static`，只读 handle 的 `Version`，看不到 archetype/record；fd302c9 的 `DestroySingle` 也已在 `RemoveAt` 之后调用。该句应在下次代码清理时删除 | 2026-11-30 wave-1 diff 复审（`26a215e` 起方法即 static） |
| `GetRecordFast` 名字带 `Fast` | 名字不诚实，应改名 | 非 bug：wave 1 起其 XML 已写明真实合同（调用方已证明存活，只省重复检查），改名只换字面量与 ldstr，无收益 | wave 2 X28 复审 |

### Query / ChunkView / 有序查询

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `QueryCache.EnsureRefreshed` + `Archetype.PromoteToChunked` | flat ChunkView 在 archetype 晋升后读到空 `_data`；只比 `ChunkCount` 看不出晋升 | 非 bug。flat 存储是 chunk 0，晋升把同一对 flat 数组直接变成 segment 0，所以指向 chunk 0 的 view 晋升后仍有效，`ChunkCount` 也不变（2026-11-30 前 flat view 存 `-1`，当时必须比 mode-aware shape）；追加段才改变 `ChunkCount` 及 World 的段追加计数，匹配段总数变化才重建 views。并发结构写仍被禁止 | `PromoteToChunked` / `ChunkView` 代码走读；`ArchetypeTests.Entity_rows_read_back_after_promotion`、`ChunkColumnIndexTests.TryGetSpan_*` |
| `ChunkView.GetSpan` / `TryGetSpan` | 返回 span 跨结构变更后仍应有效 | 非 bug，是借用期契约。结构变更后 view/span 全部失效。2026-11-30 起不再有公开列号（`TryGetComponentIndex`/`UnsafeGetComponentSpanAt` 删除），"拿一个原型的列号读另一个原型"已不可表示 | `ChunkView` XML + Debug mismatch tests |
| entity query enumeration 期间结构变更 | cached backing array/count 可能跳过或重复实体，应在每次 MoveNext/ForEach callback 后用全局 version 检查 | 非 bug，是 entity enumerator 与 chunk span 的 unchecked borrow 契约；禁止在迭代期间结构变更，Release `MoveNext` 不增加全局状态读取与分支 | `Query` XML、`kb-core-ecs.md` 借用期契约、`kb-hardening-roadmap.md` M6 明令不修改 MoveNext 热路径 |
| `Query.ForEachChunk` / entity query callback 嵌套同一只读 query | 内层 `EnsureRefreshed` 重入 refresh lock 会死锁或改坏外层枚举状态 | 非 bug。Monitor lock 同线程可重入，每次枚举器/Span 都持有独立迭代状态；前提仍是回调内不做结构变更 | 嵌套控制流走读 + QueryCache double-check；parallel scratch 的独立缺陷由对应 `BUG_` 测试守卫 |
| `OrderedComponentEnumerator` comparison 内嵌套排序 | 内外排序会共享 comparer 或 pooled buffers 并互相改写 | 非 bug。比较 delegate 由 `ComponentSortEntry<T>.Order` 在每次 `OrderByComponent` 调用时新建，不可变，可被并发/嵌套枚举共享；每个 enumerator 独立租用和归还自己的 buffer（`ComparisonCache` 于 2026-11-30 删除） | `OrderedComponentEnumerator.Initialize` / `Dispose` 与 `ComponentSortEntry<T>.Order` 走读 |
| `Query.OrderByComponent<T>(Comparison<T>)` 每次调用约 88 B | 有序查询应零分配；改用 `IComparer` struct 可省掉 delegate | 接受，非 bug。分配是 `ComponentSortEntry<T>.Order` 的闭包 + `Comparison` delegate，每次 `OrderByComponent` 调用一次；.NET 8 的 `MemoryExtensions.Sort` 配 `IComparer` struct 内部同样会建 delegate，换写法省不掉。枚举本身（含重复枚举）零分配；XML 已写明"每次调用分配一个小 delegate，保留返回的 query 可避免" | 2026-11-30 最终审阅分配测量；`Reenumerating_an_ordered_component_query_does_not_allocate`；`Query.OrderByComponent` XML |
| `ChunkView.GetSpan<T>` 在 Release 不检查 `T` | 缺组件应像 `World.Get` 一样抛点名实体/类型的异常 | 非 bug，显式快路径合同：两种存储模式在 Release 都抛 `IndexOutOfRangeException`，Debug 先断言；可选组件用 `TryGetSpan<T>`。2026-11-30 前 flat 原型抛 `ArgumentException`、segment 抛 `IndexOutOfRangeException`（同一快路径两种失败方式）；`3111d75` 让两种模式都走 `GetComponentIndexFast` 并新增 `TryGetSpan<T>`，行为变化写在 `CHANGELOG.md` | `ChunkColumnIndexTests.GetSpan_of_a_missing_component_throws_IndexOutOfRange_in_both_storage_modes`（`07308b4` 加入，`#if !DEBUG`） |

### 并行 Query

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `ParallelQueryRunner.RunCaller` 的 context=null 路径 | `SuppressFlow()` 下 callback 修改 AsyncLocal/culture 留在 caller，是否丢失旧 TPL 的隔离 | 非回归：旧 `Parallel.For` 在 caller 参与时同样保留修改，正常 flow 的恢复承诺不能扩为显式抑制 flow 后仍隔离。保留现状并明确文档边界 | `artifacts/parallel-zeroalloc-20261010/baseline/suppress-flow/`：Release 16CPU `run-default-3.log`、CPU1 main/满 max1 pool caller `run-cpu1-2.log`，成功/异常均实际观察 caller 参与，旧TPL与公开Query的scope内外值、flow flag、异常一致，exit0；旧TPL也可能将callback交给worker，不承诺固定caller参与次数 |
| `ParallelQueryRunner` 每次调用 O(views) 复制分区 | 视图很多时分区成本可能超过收益 | 可接受。分区数 ≤ threads + views，buffer 复用、零分配；S14 不变、S16 偏斜场景约 4× | `FrifloGameScenarios.Perf -- S14/S16`（`kb-changelog.md` 2026-11-30） |

### CommandStream / FrameDelta / Replay

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `EntityFieldResolver` offset cache | struct layout 后续变化使缓存失效 | 非 bug。运行进程内 Type→ComponentType 与 CLR layout 固定，offset 首次按实际 type 计算 | `EntityFieldResolver` 代码走读 |
| ~~`CommandStream` Debug-only `_pendingBatchDeferredEpoch` / async handoff 字段分类测试~~（**已退役**：2026-11-30 handoff 与反射分类测试一并删除） | 未分类字段可能应跟随 frozen state 转移 | 非行为 bug。该字段仅属 live stream 的 placeholder epoch 检查；handoff 前解析占位符，swap 后递增 epoch 并清空数组。原测试名单漏收它，应归为 `nonSwapped` | `CommandStream_state_fields_are_explicitly_classified_for_async_handoff` Debug/Release 回归；`CommandStream.Submit.cs` 两条 handoff 路径与 `FrozenState` 字段清单走读 |
| ~~`CommandStream.Submit.cs` 的两个 `Task.Factory.StartNew(static..., state, ...)`~~（**已退役**：2026-11-30 async 删除，src 不再创建 Task） | 缓存静态 callback 后仍创建 Task，是否也是并行 Query 的同族隐藏分配 | 不属于同一同步入口合同：这里显式返回异步 Task，保留其完成和多次 await 生命周期；本次不以零分配为由改公共返回类型，也不把整个库所有 API 宣称为 0 B | 全 `src/MiniArch` 搜索 `Parallel.For` / `Task.Run` / `Task.Factory` / `QueueUserWorkItem`，并对照 `SubmitAndSnapshotAsync` / `SubmitAndSnapshotIntoAsync` 的公开签名与静态 state handoff |
| `CommandStream.Replay` 失败后的 `_replayTrackedBySeq` | 失败 Replay 残留 tracking 会在下一帧错误解析旧 `EntitySlot` | 非 bug。合法的下一帧 `Snapshot() → Clear()` 会以新 tracking 替换旧数组；异常后显式 `Clear()` 也会丢弃残留。只有把其他 stream 的 delta 配合 `resolveSlots:true` 才能复现错解析，但该调用违反“只解析本 stream 自己 delta”的契约 | 失败发生在 materialize 后的最小 delta + 下一帧同 stream Snapshot/Replay witness；`Snapshot`/`Clear` tracking 发布控制流走读 |
| `FrameDelta.Validate` embedded placeholder + `Reserve → Release` | component Entity 字段引用最终被 Release 的 placeholder 看似应因目标未 Create 而拒绝 | 非 bug。placeholder 在 Reserve 时已确定性映射成 real handle；component 允许保存之后失活的 Entity，正如它可保存后来 Destroy 的实体。Validate 只要求引用前存在可解析映射，不要求帧末存活 | `ReplayCore` 在 Reserve 写 placeholder map，Release 不抹映射；`ResolveInPlace` 解析成原 version，随后 slot version 前进使其成为普通 stale handle |
| immediate `Create → Destroy → Destroy → Snapshot().Validate()` | public API 可达且能生成被 Validate 拒绝的 delta，是否必然是库 bug | 非 bug：用户明确取消后的 pending 句柄不能继续作为命令目标；该序列是非法输入，校验拒绝 released entity 符合契约。deferred 路径当前的 no-op 容忍不扩为通用保证；不为非法输入新增跟踪或放宽 wire 校验。与 World span 显式支持 duplicate/stale 输入无关 | 2026-10-11 用户契约裁决；`CommandStream.Destroy` / `FrameDelta.ValidateOperationTargetState` 走读；上轮 `double-destroy-7.0.0-final.log` 与 `double-destroy-current.log` 的失败是非法输入见证，不是待修回归 |
| `CommandStream.Clone` 不再扫描 cancelled-pending 表 | 不扫取消表就可能成功 Clone 已取消 source | 非 bug。成功取消会给 batch 标记 Canceled、real-id 释放并推进版本；Clone 后续两级查找仍拒绝。已删除取消表扫描，保留 queued existing Destroy 检查 | `CancelPendingEntity` → `ReleaseReservedEntity` → `PendingIndex`/`TryGetLocation` 走读；`Clone_throws_after_destroy_in_same_buffer` 与 immediate/deferred `Clone_throws_after_destroy_pending_source_in_same_buffer` 的 Release/Debug 回归通过，后者还检查 `OperationCount`/Validate 和无遗留 reservation |
| `ComponentStore<T>` 的 `entry.Entity.IsPlaceholder` 分支（`PruneStale*`、`ReplacePlaceholders`） | store 条目可能是 placeholder 句柄，需要解析 | 死分支，**2026-11-30 已删除**。`CommandStream.Add/Set/Remove` 只在 `!entity.IsPlaceholder` 时 Append，store 永不存 placeholder 句柄；`IsAlive` 的 `(uint)Id` 边界也已拒绝 Id=-1。`ReplacePlaceholders` 同时改为空 offsets 提前返回，无 Entity 字段的类型不再空转 | 2026-11-30 `CommandStream.Record.cs` 三个写入口与全仓调用点 grep；Release/Debug 全量回归 |
| `CommandStream.Clear` 的 cancelled 分支 `TryReleaseReserved` | 取消的 batch 需要在 Clear 时归还 reservation | 空操作，**2026-11-30 已删除**。immediate 取消在 `CancelPendingEntity` 已 `ReleaseReservedEntity`（version+1），旧句柄必然 version 不符；deferred 取消保持 Id=-1 已在前面 `continue` | 2026-11-30 `CancelPendingEntity` / `ReleaseReservedEntity` / `TryReleaseReserved` 走读；Release/Debug 全量回归 |
| 旧 `CommandStream.PrepareStores` 的 `buildSetLocationCache &= CanReuseSetLocationCache(...)`（2026-12-13 整套位置缓存已删除） | Snapshot 不建 Set-location cache 时也需扫描 stores | 白扫，**2026-11-30 改为 `if` 短路**。`&=` 不短路，`Snapshot`/`SnapshotInto`（参数为 false）每次都全扫 stores 的 `HasStructuralCommands` | 代码走读；行为不变，Release/Debug 全量回归 |
| ~~`SubmitAndSnapshotAsync` / `SubmitAndSnapshotIntoAsync` 每帧调用而不 await~~（**已退役**：2026-11-30 API 删除） | 后台 worker 慢于一帧时缓冲回收失效 | 非 bug，是使用契约，**2026-11-30 写入 XML**。`SwapOutState` 只在上一 task 已完成时回收 `FrozenState`，否则新建一整套空 store（随后重新扩容），旧套交给 GC | `TryReclaimPending` / `SwapOutState` 走读 |
| `CommandStream.Destroy` → `DestroyEntities` | deferred consume 仍需替换这张队列中的 placeholder | 当前无此生产者：合法 pending Destroy 当场取消、未知 placeholder 不 Append。已删除 Destroy 专用 placeholder 分支/resolve 循环，仍保留非法 handle preflight 和组件内 placeholder 解析 | 全仓 producer/writer 搜索与独立源码审阅；`BUG_snapshot_rejects_invalid_explicit_entity_shapes` 的 Release/Debug 回归及同步/async/多 host soak 通过。最终范围见 `kb-safety-proof.md` |
| `CommandStream.Submit` / `PrepareAsyncHandoff`（后者 2026-11-30 删除）的第二次 `PreValidatePendingSlots` | `AlignCancelledBatchFreeListOrder`/`ResolveDeferredCreates` 之后需再验一次 pending slot | 冗余，2026-11-30 删除。前者只重推 free entry，后者只预留 fresh id，都不能释放 pending slot | `71563ac` 走读 + 全量回归 |
| `World.ReplayCore` 在目标 cell 内解析 Entity 字段 | 先写后解析可能改坏共享 delta 或串到其他 World | 安全。只修改目标 World 的目标 cell，delta buffer 只读 | `Contract_replay_resolves_entity_fields_in_target_cells_for_create_add_and_set`（两个不同 allocator 的 World，delta 字节不变） |
| nested `LayoutKind.Auto` 拒绝未进入 CommandStream preflight / `FrameDelta.Validate` | 含 `DateTime` 字段的组件让 Submit/Replay 在帧中途抛错并部分应用 | 非新缺陷。准入一直在原型构造（`ThrowIfManagedComponent`），preflight/Validate 从未检查 Auto；2026-11-30 只换了谓词（任意深度），没改时机。与"2026-08-06 零校验重构审阅"索引里 LayoutKind.Auto 行（源端原型构造兜底）同一设计 | wave-1 diff 复审：fd302c9 的 `FieldKinds<T>` 与 `Validate` 同样不查 Auto |
| ~~CommandStream async worker 与主线程读 `FrozenState`~~（**已退役**：2026-11-30 删除） | 数据竞争 | 非 bug，handoff 后 frozen state 只读；主线程只在 task 完成后回收 | commandstream 子树审阅走读 |
| `CommandStream.CopyComponentsFromBatch`（Clone pending source）把源链反序复制 | clone 的组件链顺序与 source 相反，可能改变 archetype 布局或 wire 字节 | 非 bug。链顺序不进结果：`Signature` 排序决定 archetype，`EmitCreate` 按 type id 排序写出；旧实现经 dedup 同样反序 | 2026-11-30 byte oracle：4800 个随机帧（含 Clone）重构前后 Snapshot 逐字节相同，Submit/Replay checksum 一致 |
| `CommandStream.RemoveBatchComponent` 摘节点后 `_batchBuf` 留下孤立字节 | 录制期折叠的 Remove 泄漏 batch buffer | 非 bug。孤立字节只活到本帧，`ResetFrame` 把 `_batchBufLen` 归零；`GetSnapshotCapacityHint` 用 `_batchBufLen` 估算只会偏大，不影响正确性 | `ResetFrame` / `GetSnapshotCapacityHint` 走读 |
| `PreValidatePendingSlots`（录制期折叠后） | 只剩一次调用，是否整个可删 | 不可删。未经 `Validate()` 的畸形 delta（裸 Release op）经 Replay 可在 Submit 前释放本 stream 的 pending slot；epoch 快路径让常规帧零成本 | 2026-11-30 调用链走读；`ReservedReleaseEpoch` 写入点搜索 |
| `SnapshotInto` 写出中途超预算抛错 | target 半写、录制帧被消费或 World 被改 | 非 bug。写出只读录制帧与 World；`catch` 中 `target.Clear()` 后重抛，`_pendingReplay` 不置位，同帧仍可 `Submit` | `BUG_snapshot_paths_reject_MaxFrameBytes_without_world_mutation_and_leave_target_empty` |
| `ComponentStore<T>.ApplyToWorld` 的平坦列基址 | 结构迁移扩容后 Set 写入旧数组 | 2026-12-13 合并 Set 循环、删除位置数组和 `SetComponentAtFlat`/`GetColumnByteOffset`；遇到 Add/Remove 即清 last，下次命中重取基址 | `CommandStreamStorageTests.Set_reload_after_add_grows_the_destination_column`；游戏 A/B 与 Hero 门禁见 `kb-command-stream.md` |
| `Submit` 单遍判活 | 新创建可能让失效 Set 复活；全部 stale 可能覆盖待 Replay 的 slot | 有 pending 或需要引用检查时先 prune；全 stale 且无其他命令时只清 store 和帧戳 | `A_pending_create_cannot_revive_an_earlier_stale_set`、`All_stale_submit_does_not_consume_a_saved_replay_registration` |
| `ComponentStore<T>.OverlayEntityEntries` | Clone 索引在 `Validate` 压缩后仍指向旧位置 | 发生压缩时同 Clear 一样丢弃索引；增量链按实体完整句柄和记录顺序匹配 | `Repeated_clone_preserves_overlay_order_across_append_prune_and_clear` |
| `HardeningEdgeCaseTests.Replay_create_with_huge_entity_id_without_validate_fails_without_growing_storage` | 未经 `Validate` 的 Replay 遇到超大 entity id 必须抛某个特定异常类型 | 非 bug：合同只有内存安全——会失败、不是 `OutOfMemoryException`、`EntityCapacity` 不增长到该 id；异常类型不是合同（原测试钉 `IndexOutOfRangeException`，2026-11-30 放宽）。鬼实体泄漏见 `FrameDeltaAttackSurfaceTests.Replay_without_validate_accepts_create_without_reserve_and_leaks_ghost` | 该测试本身 |
| `CommandStream.AlignCancelledBatchFreeListOrder`（Submit 前按 batch 顺序 `RepushFreeIds` 仍空闲的取消项） | 录制期折叠后取消已即时释放 id，这一步像是冗余，可删以简化 | 不可删。immediate 模式下取消的 id 立刻回到 free-list，同帧后续 Create 会复用；不重排会让 Submit 与 Replay 的 free-list 演化顺序不同，id 与 wire 字节随之改变。没有取消时直接 `return`，零成本 | 2026-12-01 `CancelPendingEntity` → `ReleaseReservedEntity` 与 Submit 预留顺序走读；`_cancelledBatchCount == 0` 提前返回 |
| `CommandStream.DeferredIndex` | 取消后旧 seq 仍能匹配 | 2026-12-13 直接用 batch 下标，无独立映射；必须是 deferred、本帧下标且未取消 | `CommandTimelineTests`、`PlaceholderMapReuseTests`、real/deferred 差分 |
| `ComponentStore.PreflightValidate`（2026-12-01 删除 `PreflightSetOnly` 与 `useSetLocationCache` 参数） | 只读 Set store 改走 `PreflightMixed` 会改变 `Validate()` 的首个错误或消息 | 非 bug。Set-only store 的 presence 不会在帧内变化，`PreflightMixed` 按同样顺序在同一条目抛同一消息；原 `PreflightSetOnly` 写的 set-location 缓存在下一次 consume 的 `PrepareForConsume` 里一定先被清掉（2026-12-05 起 `PrepareForConsume` 开头直接置 `_setLocationCacheKind = None`，`ResetSetLocationCache` 删除），从未被读到 | `Validate` → `PrepareStores` → `PrepareForConsume` 调用链走读；CommandStream Validate 相关测试全量回归 |
| `ComponentStore.ApplyToWorld` 不再看 `_allSetKind`，没有 set-location 缓存的 store 一律走 `ApplyMixed`（2026-12-01 删除 `ApplySetOnly`/`ApplySetOnlyUncached`） | 带缓存种类的 store 可能含 Add/Remove，或 Set-only store 走 `ApplyMixed` 会改变结果 | 非 bug。缓存只在 `PrepareForConsume` 里对 `_allSetKind` 的 store 建，prune 不会加入结构性条目；`ApplyMixed` 的 Set 分支与原 uncached 循环逐行相同（同样的原型/列缓存和缺组件消息） | 两条路径对照走读；setmix lab Submit 持平；Release/Debug 全量回归 |
| `CommandStream.CloneMaterializedComponents` 改为把 store 条目直接叠到 clone 链（2026-12-01 删除 `ComponentMerger`） | 叠加顺序与旧的合并器不同，Add→Remove、Remove archetype 组件、Set 覆盖等组合可能得出不同组件集或字节 | 非 bug。链先拷 archetype 组件，再按 store 条目顺序执行 Remove（摘节点）或写入（覆盖/追加）。最终集合只取决于每个类型的最后一条命令，与旧合并器一致；链顺序不进结果（见上方 `CopyComponentsFromBatch` 行） | byte oracle 4800 帧（含 Clone）Snapshot 逐字节相同、Submit/Replay checksum 一致；Clone 相关测试 Release 全量回归 |
| `World.ReplayCore` 的 Set 缓存（`setArch`/`setComp` → 列、元素大小、是否含 Entity 字段，整次 replay 有效） | 两个 Set 之间的 Add/Remove/Create/Destroy、chunk 晋升或原型扩容会让缓存的列或大小过期 | 非 bug。缓存键是原型对象和组件类型。原型的列号和元素大小在构造后只读（字节偏移则可能变），原型只增不删；行号每个 op 都重新经 `RequireLocation` 读取；晋升只改存储，列号不变 | 2026-12-01 对抗审阅（4 维度，0 条发现）；`Archetype` 构造与 `_columns`/`_elementSizes` 只读字段走读 |
| `World._replayCreateArchetypes`（2026-12-02 由单槽 `_lastReplayCreateArchetype` 改为 4 槽按序扫描、未命中轮转替换；wire 类型列表等于某槽原型 signature 时复用，列号 = 序号） | 跨 replay、RestoreState 或不同 delta 复用会写错原型或列；槽替换会改变原型创建顺序 | 非 bug。命中条件是类型列表与 signature 逐项相等，所以命中的原型就是 mask 查找会返回的那个（且已存在），列 i 就是 signature 第 i 项；未命中照旧走 mask 查找并创建，槽内容只影响是否省掉查找，不影响创建顺序或行分配。未排序或含重复的列表永远不命中。原型只在 `Dispose` 清空，`Dispose` 同时清槽；RestoreState 只 `ResetCount` 同一批原型 | 2026-12-01 对抗审阅；2026-12-02 byte oracle、soak/lockstep determinism 与 Release/Debug 全量 |
| `FrameDelta.Validate` 的单张状态表（2026-12-02 取代 Reserved/Terminal/Created/Destroyed 四个 `HashSet`：`Dictionary<Entity, byte>` 存 Reserved/Created/Released 生命周期 + Destroyed 标志，`ReservedCount` 计数） | 合并后错误判断或报错先后变了；同一实体既 Created 又 Destroyed 时丢状态 | 非 bug。原 Terminal = Created ∪ Released、Created ⊂ Terminal，生命周期互斥，所以三个集合等价于一个 2 位状态；Destroyed 可叠在任何状态上（含帧前已存在、无生命周期的实体），单独占一位。各分支的检查顺序与消息逐字保留；失败时表里可能多一个默认项，但抛出的调用从不归还状态 | 200 个 Validate/FrameDelta/Robustness/Replay 相关测试 + 全量；soak/lockstep determinism |
| `FrameDelta.Validate` Add/Set 跳过重复的 (type, size) 检查，`hasEntityState` 用局部变量 | 跳过检查会漏报第一个错误；局部标志过期 | 非 bug。已注册 id 的大小和 Entity 字段偏移不会变，并发注册也不会让通过过的组合失效，所以同一 (type, size) 第一次出现时的检查覆盖后续；第一个出错的 op 仍在同一位置以同样消息抛。状态只在 Create 与生命周期分支变化，而这些 op 一旦通过必然留下一项，所以那里直接置 true | 同上 |
| `World.ReplayCore` 的 Set 基址缓存（`setBase`：flat 原型的列基址，`setArch` 命中时复用） | 缓存的基址在 `GrowFlat` 换掉 `_data` 之后会悬空，Set 会写到旧数组 | 非 bug。非 Set op（Add、Create、Reserve/Release、Remove、Destroy）每次都先清空 `setArch`，所以命中时基址一定仍有效；Set 之间不发生存储重分配。回归测试 `Replay_set_after_archetype_growth_writes_to_current_storage` 在去掉清空时得到 X=128 而不是 2001 | 2026-12-01 去掉清空行的对照实验；`GrowFlat`/`AddEntity`/`MoveEntity` 路径走读 |
| `FrameDelta.OpDecoder.ReadVarintAt` 快路径去掉数组边界检查 | 能省 varint 读取的边界检查 | 不做，且不是成本。decode-only 45 → 45 µs，Replay 68 → 69 µs。边界检查依赖 `_end ≤ _buffer.Length` 这一 wire 输入的安全前提，保留 | 2026-12-01 实验（临时改快路径，测完还原） |
| 旧版 `World.TryRemoveFromFreeList` 尾部快路径 | 先查尾部会改变 free-list 顺序 | 非 bug。移除尾元素后没有需要左移的元素，结果与原循环在 `i = last` 时完全相同 | 2026-12-01 走读；byte oracle、lockstep soak |
| `CommandStream._materializePlans`（2026-12-01，4 个计划：链上类型序列 → 原型与每个节点的列号，跨 Submit 保留；2026-12-02 起不再按 MRU 排序，未命中轮转重建） | 跨 Submit 持有的原型引用会过期；同一组件集合以不同 Add 顺序出现会共用错列；轮换淘汰或重建中途抛异常会留下类型与列不配套的计划 | 非 bug。原型只增不删（只在 `World.Dispose` 清空），`_world` 只读；计划按链上类型**精确序列**匹配（先比 Count），顺序不同就是另一个计划，列号各自按类型查，指向同一原型；重建开头先置 `Count = -1`，完成后才写回；数组只增不减，只比较前 Count 项。行分配与写入顺序仍是 batch 顺序，原型创建顺序不变 | `Pending_creates_cycling_more_shapes_than_plans_keep_their_values`（去掉类型比较的变体会失败）；byte oracle、soak/lockstep determinism |
| `CommandStream.Batch.TypeBits`（2026-12-02，每个 pending batch 链上出现过的类型 id % 64） | Remove 不清位、id ≥ 64 会撞位，Add 可能跳过已存在的节点，追加出重复类型 | 非 bug。位只用来证明“不存在”：位为 0 时类型一定不在链上（每个追加都经 `CommitBatchComponent` 置位，batch 只由 `AllocBatchSlot` 清零）；位为 1 时照旧走链查找。陈旧位与撞位只会多走一次链 | 全量 Release/Debug；`Pending_entity_duplicate_Add_does_not_create_corrupted_archetype` 等链折叠测试 |
| `World.DestroyEachIfAlive`（2026-12-02，Submit 的 Destroy 阶段：swap-remove 只动 entity 列，被搬动行的组件字节最后才从它最初的行拷一次） | 推迟的拷贝源会在调用中被覆盖；同一实体被搬两次会记错源行；存活行布局或空闲列表顺序与逐个删除不同 | 非 bug。字节只从末行往下搬，计数只减不增，所以源行始终在 archetype 最终计数之上，调用中不写任何行；只记第一次搬动（按 `_destroyVisitedGen` 标记），那时实体还在原行；被搬动后又被删的实体最后不拷。所有容量在动行之前预留，中途不会抛。死区字节与逐个删除不同，但 checksum、快照只读计数以内的行。8 个及以下逐个删，不分配按槽位的标记 | `Submit_destroys_leave_the_same_world_as_destroying_one_by_one`（flat 部分清空、三段 chunked 跨段搬动、整清、乱序、重复与已死句柄；去掉补拷或每次搬动都记录的变体都会失败）；byte oracle、soak/lockstep determinism |
| `CommandStream` 的 mask cache（`_maskCache`/`_lastMask*`/`ResolveArchetype`，2026-12-01 删除） | 计划未命中直接调 `World.GetOrCreateArchetype` 会变慢，或改变非 canonical（id ≥ 512）原型的解析 | 非 bug。旧缓存对非 canonical mask 本来就直通 World；canonical 路径 World 的 `_archetypeByMask` 字典比 8 槽线性比较 64 字节 mask 更快（createrr 计划全未命中：Submit 127 → 101 µs） | seglab createrr A/B；全量 Release/Debug 回归 |
| `CommandStream._pendingBatch`（real id → batch 下标，2026-12-05 起不再写 -1 哨兵：`Clear` 不逐项重置、取消不抹映射、`ResolveDeferredCreates` 不登记 real id、扩容新槽为 0） | 上一帧留下的旧下标会让本帧的 Add/Set/Remove/Destroy 把一个已存在实体误当 pending，或让取消后的句柄再次命中 | 非 bug。唯一的读者 `FindReal` 对表项本来就要求“下标 < 本帧 batch 数、batch 未取消、batch 仍持有这个 (id, version)”，陈旧或为 0 的表项只会落到 false；本帧登记过的 id 写入点（`ReserveReal`）先于任何读。取消时 `Canceled` 置位，所以不抹映射也不会再命中。deferred 流的 real id 只在 Submit 内产生，Submit 的 `finally` 一定 `Clear`，之后不会再有录制读它 | `Existing_entity_inside_the_pending_id_range_is_not_a_pending_batch`（旧表项指向本帧一个活 batch 时 Set 与 Destroy 仍走已存在实体路径）；`_pendingBatch` 读写点搜索；Release/Debug 全量、byte oracle |
| `FrameDelta.OpDecoder` 不再逐 op 计数（2026-12-05，`MaxOpsPerFrame` 只在 `Deserialize` 的 `CountOperations` 检查） | 不经 `Deserialize` 的 delta（`SnapshotInto` 产物、测试直接构造的 `_buffer`）在 Validate/Replay 时不再受 op 上限保护 | 非 bug。writer 的 `BeginOperation` 在 `_opCount` 达上限时就拒绝写入，所以本地产物不会超；`Deserialize` 是唯一的 wire → delta 入口，超额在那里抛同样的消息。decoder 只读 `_end` 以内的字节，op 数本身不是内存安全前提 | `Deserialize_rejects_delta_exceeding_MaxOpsPerFrame`、`BUG_Snapshot_rejects_more_than_MaxOpsPerFrame_before_writing_delta`；`GetDecoder()` 调用点搜索 |

### 读模型（ComponentBucketQuery / FrameLookup）

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `ComponentBucketQuery.Get` + short destination | 返回值大于 destination 长度看似“写入计数”越界 | 非 bug。实现有意返回总匹配数并只写入前缀，用一次扫描同时报告截断；空 destination 即只计数（`TryGet`/`Count` 于 2026-11-30 删除）。XML、参数名和知识页已与该契约对齐 | `Short_destination_reports_total_match_count` / `Empty_destination_reports_match_count_per_key` |
| `FrameLookup.EnsureCapacity` / `ComponentStore<T>.EnsureSetLocation*Capacity` | 是否也混用了 key/group 与 row/entry 的容量维度 | 非 bug。FrameLookup 分别维护 key 和 row 容量（2026-11-30 起由 `_keys.Length` / `_flatRows.Length` 推导，共用私有 `Grow(keySlots, rowCapacity)`）；Set location 的 row/archetype 都按 entry 索引，不是 unique-archetype 分组数组 | 同族搜索 `Ensure*Capacity` / `Array.Resize` 后核对分配参数与索引；World visited 的 entity-slot 维度及 row marks 的原型行维度仍必要 |
| `FrameLookup.FindSlot` / `FindOrCreateSlot` 的无界 `while(true)` 探测 | 表满时可能死循环 | 非 bug。新 key 在负载达到 0.5 时被拒、rehash 只去更大的表，所以总有空槽 | `BUG_key_capacity_lookup_*` + 代码走读 |
| `FrameLookup` 的布局依赖随机化的 `GetHashCode` | 跨进程不确定 | 非 bug，只影响内部槽位，查找结果（索引器返回的行 span）不依赖它 | query 子树审阅 |

### Watch

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| pending `Create+Add/Set/Remove` | 应暴露每个中间 Watch event | 非 bug。pending batch 契约只 materialize 最终状态 | pending Watch/transition parity tests |
| `EntityVersionSet` 以版本 0 表示"不在集合" | 合法的版本 0 handle 会被误判为缺席 | 非 bug。活实体版本从 1 起，`NextEntityVersion` 回绕到 1；FrameDelta/WorldSnapshot 拒绝版本 0 | `World.EntityLifecycle.NextEntityVersion` + recycled-entity watch 测试 |

### 持久化、回滚与诊断

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| v5 `Save/Load` → `Destroy(query)` → placeholder `Replay` | 单端读档后相同命令可能分配不同 ID，是否违反 v5 或 Replay 合同 | 非 bug：v5 规范化行序，单端 Load 与未重载端没有相同物理历史；`Destroy(query)` 按物理行回收，分歧在 Replay 前就已产生。单端恢复改用 `SaveCheckpoint/LoadCheckpoint`，见 `LockstepCheckpointTests` | 2026-12-12 Release 四实体反例及双端 Load 对照见 `kb-lockstep-playbook.md`“单端读档与继续模拟” |
| `RestoreState` 保留 capture 后创建的空 archetype | query 会把空壳当活数据 | 非 bug。archetype append-only，QueryCache 可见但 entity count 为 0；canonical Save/Checksum 自 2026-09-28 起不观察空 archetype，所以残留空壳不改变 canonical 字节 | restore/query tests + `CanonicalChecksum_returns_to_capture_value_after_new_archetype_is_rolled_back` |
| canonical `Save` 丢弃空 archetype / 旧 v5 payload 重存不保留原字节 | 往返丢失可观察的 World 结构，违反 `Save(Load(Save)) == Save(world)` | 非 bug。canonical 内容的定义是活实体 + 存储形状（initial archetype capacity（原称 chunk capacity）、slot table、固定为 0 的关系计数、free list）；空原型不承载活数据。旧**无层级** payload 仍可 Load，重存得到规范化字节（单向可读）；非零关系计数明确拒绝；`Save(Load(Save(x))) == Save(Load(x))` 仍成立；query 顺序由签名决定，与空原型无关 | `Save_load_omits_empty_archetypes_without_changing_query_order`、`Legacy_v5_payload_with_empty_archetype_loads_and_resaves_canonically`、`Snapshot_with_only_empty_archetypes_round_trips_without_schemas_or_archetypes`、`Legacy_v5_payload_with_live_and_empty_archetypes_preserves_live_data`、`Save_ignores_unsupported_component_shape_used_only_by_empty_archetype` |
| `RestoreState` 不清每 World Create 缓存 | 缓存会指向快照后新增、回退后被清空的原型 | 非 bug。`RestoreState` 清零再恢复实体数，原型对象仍在 `_archetypes`；Load/Clone 在新 World 初始化，不再对用过的 World 清空原型 | `RestoreCreateArchetypeCacheTests`（零分配 + 退回后复用同一原型）及 `BUG_snapshot_slot_initialization_rejects_reused_world_without_losing_archetypes` |
| `ComponentPlan.IsNative` / `WriteRows` | 等宽但字段名反序、非 0/1 bool 或跨段死槽被当成原始 wire | 非 bug。计划同时要求小端、等宽、leaf 顺序连续、无 bool；块长只取活行。v5 乱序按同一组行号取 id 与列 | `ChecksumColumnTests` 独立物理哈希与往返、`V5FormatSentinelTests`、`--checksums` 跨版摘要 |
| `WorldSnapshot` v5 canonical traversal / `WorldValidator` scratch state | 嵌套调用可能复用 scratch collections 并覆写外层排序/枚举状态 | 非 bug。v5 snapshot/checksum 的 schema、archetype、row scratch 为 per-call state，尤其 `Save` 跨外部 Stream 不使用 ThreadStatic 缓冲；旧 relation scratch 子路径已退役。WorldValidator 的 ThreadStatic collection 活跃期间不调用用户 delegate 或其他重入边界 | `SnapshotWriteBufferingTests` 同池桶乱序嵌套、写失败重试隔离；`CanonicalLayout.Dispose` 与 validator 控制流走读 |
| `WorldDigest` 的类型/原型顺序 | 依赖 Dictionary 枚举或组件注册顺序，逻辑相同的 digest total 可能分叉 | 非 bug。2026-11-30 起 digest 用 `IncrementalHash` 流式计算：类型按 AQN identity 显式排序，组件哈希按 entity id 顺序，原型哈希按物理行顺序；原 `CombineTypeDictHash`/`CombineIntDictHash`/`HashBuilder` 已删除 | fresh-process 注册顺序测试同时比较 digest；`WorldDigestTests` |
| `WorldSnapshot.Load` / `World.RestoreState` | 恶意输入或错误 snapshot 在恢复中途抛错会留下对调用方可见的半恢复 World | 非 bug（非灾难性异常边界）。持久化 Load 在注册 schema/构建 World 前 dry-validate 完整 payload，构建的是未发布局部 World；in-memory snapshot 是绑定源 World 的 opaque trusted handle，public ownership/recycle 校验均在 mutation 前。仅 OOM/灾难性内部失败不承诺 rollback | Load 两阶段控制流、`Snapshot_load_does_not_register_schema_type_when_later_payload_is_invalid`、RestoreState source/recycle tests 与完整 persistence 回归 |
| `World.RestoreState` 不再调 `RecalculateReservedCount()` | 恢复后 reserved 计数需要从 records 重算 | 非必要，2026-11-30 已改为置 0 + `Debug.Assert(CountReservedSlots() == 0)`（`AssertNoReservedSlots` 已并入 `CountReservedSlots`）。`CaptureState` 要求 `_reservedCount == 0`，所有合法 mutation 维持 `reserved == slot − free − occupied`。Load/Clone 的重算**必须保留**（源 World 可带 reservation） | 不变量逐入口走读；Debug 全量测试覆盖断言；Load/Clone 由 `BUG_snapshot_round_trip_preserves_reserved_entity_count` / `BUG_clone_preserves_reserved_entity_count` 守卫 |
| `WorldDiff.AssertNoPendingReservations` 读 `World.ReservedCount` | 计数器可能与 slot 表不一致，不如重扫 slot | 非 bug。所有改变 slot 状态的路径（`ReserveEntity`、`EnsureReplayReservation`、`TryReleaseReserved`、`PlaceEntityInArchetype`）与计数同步且中间不抛；Clone/Load 从 slot 重算，RestoreState 置 0 并 Debug 断言 | wave-1 diff 复审逐入口走读；不一致只能由反射写字段造成（`BUG_WorldValidator_detects_reserved_count_mismatch`） |
| `WorldSnapshot` Save/Checksum 的原型顺序（不再自行排序） | 删掉 Save 侧的签名排序后字节或 Load 校验会变 | 非 bug，但有耦合。`World.Archetypes` 由 `PublishArchetypeSnapshot` 按排序后的 AQN 身份序列插入，与 schema-index 签名字典序相同；重复签名检查不可达。**改 World 原型比较器即改 v5 字节**（例如 AQN→FullName 会改变嵌套类型顺序，Save 会写出自己 Load 拒绝的非递增签名），只有 V5 格式哨兵守护 | `413b3c8` 后 `V5_format_sentinel_pins_save_bytes_and_both_checksums` 与 fresh-process 注册顺序测试字节不变 |
| `WorldSnapshot.Load` 的 `resolvedTypes` 集合 / `EnsureImportableComponentType` 二次准入 | 去掉后可能放进重复或不支持的类型 | 冗余，2026-11-30 删除。schema identity 严格递增且必须等于 plan identity，字段 plan 是唯一准入门；`Nullable` 由 `EnsurePlanType` 显式拒绝 | `485e6fe` 后 Load 拒绝测试覆盖不可解析名、开放泛型、string、托管、Auto、`int?`、`void` |
| `WorldValidator` 的 `ArchetypeEntityCount` 检查与 `arch is null` 守卫 | 删除会丢掉 fail-safe（2026-10-15 曾明令禁止） | 不可达，2026-11-30 删除并推翻该禁令：当时 `GetEntities()` 返回 `AsSpan(0, _count)`、`EntityCount` 即 `_count`，`World.Archetypes` 从不含 null（wave 2 删除 `Archetype.GetEntities`，validator 改用 `GetEntity(row)`，结论不变） | `f3380d3` 代码走读 + `WorldValidatorTests` |
| `World.CaptureState` backup entry 按 `_archetypes.Values` 下标配对 | 依赖 Dictionary 枚举顺序 | 非 bug，entry 持有 Archetype 引用；只有零分配复用依赖下标稳定（原型 append-only） | storage/persistence 子树审阅 + `BUG_CaptureState_stays_zero_alloc_when_an_archetype_toggles_empty` |
| `RestoreState` 后 `_records` 在 slot count 之外残留旧数据 | 之后的 fresh slot 会读到旧 record | 非 bug，fresh-slot 路径（`AcquireEntityId`、`ReserveReplayFreshSlot`）都先整条写 `new EntityRecord { Version = 1 }` | storage/persistence 子树审阅走读 |

### 构建与工具

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `Directory.Build.props` 的 IDE0051/IDE0052 | 这些 IDE 分析器只在编辑器里生效，`dotnet build` 不会因未用 private 成员失败，所以 `deadcode.ps1` 需要 `/warnaserror` 重建 | 不成立：`EnforceCodeStyleInBuild` + `WarningsAsErrors` 使未用 private 成员在普通 `dotnet build` 报错；`deadcode.ps1` 因此删掉重建阶段，只扫 internal/public 与分析器漏看的成员 | 2026-11-30 wave 3：加一个未用 private 方法，构建报错 |
| 已删除的 `IntMathTests` / `ThroughputRunnerTests` / `QueryProfilingRunnerTests` | 覆盖损失：runner 参数解析与 sample `IntMath.Isqrt` 长区间回归不再有测试 | 非 bug，是已接受并记录的决定：`MiniArch.Tests` 只依赖 `src/MiniArch`，这些测的是工具 / sample，不是库。2026-11-30 最终审阅再次提出，结论不变，不要重复报 | commit `0acc31e` 提交说明；`kb-test-workflow.md` "2026-11-30 删除/合并的测试文件" |

### 已退役的层级（历史）

| 位置 | 猜想 | 结论 | 验证 |
|---|---|---|---|
| `HierarchyTable.RemoveDestroyed`（历史非 bug，能力退役） | `_firstChild` 未重置，ID 复用继承旧链 | 非 bug。先保存 slot 再把 `_firstChild[id]` 置 NoSlot，局部 slot 继续释放链 | `HierarchyTable.RemoveDestroyed` 代码走读 |
| `World.Destroy` hierarchy（历史非 bug，级联已退役） | 子树中间节点清理不全 | 非 bug。后序遍历，child 先 `RemoveDestroyed`，parent 后处理 | hierarchy cascade tests |
| `HierarchyTable.ClearHierarchyState` + surviving parent（历史非 bug，能力退役） | parent 的 stale child slot 之后会被复用并指向无关活实体 | 非 bug。该 parent slot 没有被 `FreeChildSlot`，因此不会复用；方法只释放被清实体自己的 child-list slots，并先把自己的 `_firstChild` 断开 | `ClearHierarchyState` 与 `RemoveDestroyed` 对照走读；当时 `World.Clear` XML 明示 stale-slot 边界（`World.Clear` 已于 2026-11-30 删除，本行仅作历史） |

## 决策

- public `World.Add<T>` 与 CommandStream Add 是 strict Add；已存在时抛异常。`Set<T>` 要求已存在，`Remove<T>` 缺失为 no-op。
- Submit 与 Snapshot→Replay 的操作顺序、stale filtering、placeholder resolve 和 allocator 演化属于确定性契约。
- 用户可触发的公共边界要 fail-fast；只有已经由同一 consume 阶段证明过的内部热路径才可使用 unchecked helper。
- 修复具体 bug 后要做同族 pattern scan；新增真 bug 必须有 `BUG_` witness，再把索引写回本页。

## 认知模型

本页是“结论路由表”，不是 changelog。需要推理细节时按测试名和 symbol 跳到代码；不要在这里复制提交过程或保存已删除实现的逐行历史。

## 入口

- CommandStream 当前契约：`kb-command-stream.md`
- 存储：`kb-chunk-storage.md`
- Watch：`kb-change-tracking.md`
- 当前验证范围：`kb-safety-proof.md`
- 运行审阅前：先搜索本页中的测试名、symbol 和猜想关键词

## 坑点

- “某个 preflight 已修复”不等于整个 Submit/Replay 具有事务回滚。
- 旧测试数、旧行号和旧性能样本会漂移；只把它们当历史，不作为当前完成证据。
- 已删除 API 的 bug 不应继续驱动当前设计；先确认 symbol 仍存在。
- 确定性问题经常表现为 logical entities 相同但 free-list/order/checksum 不同，不能只比 EntityCount。
