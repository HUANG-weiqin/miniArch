---
title: Knowledge Base Changelog
module: Meta
description: Chronological log of significant changes to the miniArch knowledge base and architecture
updated: 2026-12-13
---
# Knowledge Base Changelog

## 这个模块是干什么的

- 这个页负责：只记录**重大架构变更和知识库校准事件**，按日期倒序，供追溯"什么时候、为什么改"。
- 这个页不负责：当前状态。当前行为请看 `INDEX.md` 和各 `kb-*.md` 页；条目里的符号名是当时的名字。

## 架构

- 核心组成：每个事件一个 `## 日期 标题` 条目，排在本段模板各节之后，最新在上。
- 条目一般包含：范围与状态（提交区间、合并提交）→ 为什么改 → 改了什么（链接到对应模块页）→ 明确跳过的项 → 验证。

## 决策

- 小修只改对应模块页，不进本页。
- 已写下的条目保留当时事实；后来被推翻的结论在新条目里写明"推翻 / supersedes"并指回旧条目，不改写旧条目的结论。

## 认知模型

- 把本页看成审计日志，不是说明书：要知道现在怎样，去模块页；要知道为什么变成这样，再按日期回到这里。

## 入口

- 最近的变更：下面第一个日期条目。
- 按主题追溯：在本页搜索模块页名（如 `kb-chunk-storage.md`）或符号名。

## 坑点

- 旧条目里的符号、测试数和性能数字是当时的快照，可能已改名、删除或被后来的测量推翻；引用前先到模块页或代码里确认。

## 2026-12-13 World 随机访问、Query 热检查与有序整组迁移（基于 `120020c`）

- 按组件 id 同表取列号和偏移；Query 热检查只看原型数和物理追加计数；typed Submit 验证完整有序前缀后按列搬迁，未命中退回标量。运行时净减 17 行，未改公共 API、存档或 wire。保留 16 B EntityRecord。
- 同一 Release 程序 6 对 A/B：24 项乱序读写综合吞吐 +24.97%，64 原型 1024 实体完整移动 +14.3%，有序整组迁移 2.53–2.62×，乱序 −0.4%。原命令流 12 项 4 对综合 −0.13%，`snapshot-only` 独立 12 对复核 −1.91%。数据与边界见 `kb-core-ecs.md`、`kb-command-stream.md`，原理及复现见 `kb-query-invalidation.md`、`kb-perf-harnesses.md`。
- `WorldAccessTests` 新增 8 例，新旧版均通过；隔离变异分别漏掉扩容后的偏移重建、段追加计数、版本比较或末两行校验，均被捕获。Release 1116+2，Debug 1129+2，均一次通过，构建 0 警告。Hero Movement 3966.7、Attack 2495.4 rounds/s，内存 OK。
- 16000 帧跨版差分输出逐字节一致。单端 soak 2 万帧、4 host soak 1 万帧、双 determinism、BulletLockstep Slice 2–10、8/16 帧回滚 smoke 均通过；`RollbackState.Perf` 6 项稳态 0 B。

## 2026-12-13 Checksum 与快照按列编码（基于 `22328ec`）

- 两种 SHA-256 校验、v5 与 Checkpoint 共用行列写出。兼容布局按 chunk 取活行，其他布局按字段编码；v5 仅为乱序原型租行号数组，按 slot 生成排列。双校验的观察范围、文件格式和公开 API 不变。
- 7 类世界 6 对 A/B，28 项运行时测量每项 6/6 对更快，双校验及文件摘要一致；4 对完整帧，4 host、50 万实体、每帧完整校验的单端 p50 从 35.52 降到 9.81 ms。数据、边界及复现分别见 `kb-snapshot-persistence.md`、`kb-lockstep-playbook.md`、`kb-perf-harnesses.md`。
- 新增 `ChecksumColumnTests` 6 例，保存失败与重入测试覆盖乱序排列。Release 1108+2（首次仅 `ParallelQueryAllocationTests` route 2 delegate 88 B，原断言重跑全套通过），Debug 1121+2；两配置构建 0 警告。Hero Movement 3359.6、Attack 2145.0 rounds/s，内存 OK。跨版 16000 帧差分逐字节一致；单端 soak 2 万帧、4 host soak 1 万帧、双 determinism、BulletLockstep Slice 2–10、8/16 帧回滚 smoke 均通过；`RollbackState.Perf` 6 项稳态 0 B。

## 2026-12-13 World 生命周期（基于 `12fb2c1`）

- free-id 反向位置复用空闲 RowIndex，按批标洞、稳定压缩；CreateEmpty 缓存、结构边命中与行搬运简化。`CommandStream.Profile --lifecycle` 和原矩阵各 6 对，数据、收益边界及复现见 `kb-core-ecs.md`、`kb-perf-harnesses.md`。
- 新增 `RealIdBatchCancelReplayTests` 7 例，`FreeListAndDestroyScratchTests` 增验反向位置。Release 1102+2，Debug 1115+2（前两次分别仅 `ParallelQueryAllocationTests` route 2 struct、delegate 88 B；原断言第三次全套通过）；两配置构建 0 警告。`RollbackState.Perf` 6 项稳态 0 B。Hero Movement 3372.2、Attack 2048.5 rounds/s，内存 OK。跨版差分 16000 帧逐字节一致；单端 soak 2 万帧、4 host soak 1 万帧、两项 determinism、BulletLockstep Slice 2–10、8/16 帧回滚 smoke 均通过。

## 2026-12-13 CommandStream 录制与提交重写（基于 `444a4f2`）

- pending 从链表改为连续组件切片；deferred seq 直接用 batch 下标。typed store 以泛型 int ID 直索引，删除两槽 LRU、store dirty 标记及逐命令位置缓存；无 pending、无引用守卫的 Submit 边判活边应用。Clone 按需索引已录命令和销毁项。修复 id < -1 的非法句柄误命中同序号占位符；API、FrameDelta 和 Replay 路径不改。
- `CommandStream.Profile --matrix` 和 `compare.py` 固定工作量、同一 harness 二进制、每项 8 对 AB/BA。12 项吞吐几何平均 +27.59%，不含 Clone +18.48%；游戏模拟整帧 +4.77% 至 +17.20%。样本、取舍和复现见 `kb-command-stream.md`、`kb-perf-harnesses.md`。
- `CommandStreamStorageTests` 增 8 例。Release 1095+2（首次仅 `ParallelQueryAllocationTests` route 2 struct/delegate 各 88 B，原断言整套重跑通过），Debug 1108+2，两配置构建 0 警告。Hero Movement 3062.5、Attack 1897.2 rounds/s，内存 OK。跨版差分 16000 帧、单端 soak 2 万帧、4 host soak 1 万帧、两项 determinism、BulletLockstep Slice 2–10 及 LockstepFrame 8/16 帧回滚 smoke 均通过。

## 2026-12-12 单端恢复、输出缓冲与帧成本测量（基于 `a81e3bb`）

- 四实体反例说明 v5 规范化行序与未读档端可能不一致。新增 `WorldSnapshot.SaveCheckpoint/LoadCheckpoint` 独立检查点 v1，保留物理行和 ID 回收顺序；BulletLockstep Slice 10 在旧局推进后追 16 帧，双 checksum 对齐再接管。见 `kb-lockstep-playbook.md`、`kb-bullet-lockstep-demo.md`。
- 两种 Save 与两种 checksum 合并小写入，v5 哨兵和旧哈希不变。实测与不引入增量回滚的依据见 `kb-snapshot-persistence.md`。新增 `LockstepFrame.Perf`、`RollbackState.Perf --scale` 和单库 `--leader-projection`；不改跨库基准、不加通用缓存 API，见 `kb-perf-harnesses.md`、`kb-ecs-comparison.md`。
- 验证：Release / Debug 构建零警告，全量测试 1087+2 / 1100+2（Release 首轮仅已知 route 2 测得 136 B，整套重跑通过）；Hero Movement 2730.7、Attack 1714.9 rounds/s，内存 OK；回滚分配门、seed 111 单 host 2 万帧与 4 host 1 万帧、两项 determinism、BulletLockstep 2–10 通过。

## 2026-12-06 跨库性能对比刷新（分支 `refactor/hot-path-cleanup`，未提交）

- 范围与状态：刷新 `docs/comparison.md` 与 `.knowledge` 中三组跨库数字。MiniArch main `fd41789`，源码同 `0eabb55`（本轮没有改 `src/`）。CommandBufferGame 5 轮、S10Simd BDN 单次运行、FrifloGameScenarios 两轮（第 1 轮约 03:45–04:01，第 2 轮约 04:19–04:43）。
- 改了什么：`kb-ecs-comparison.md` 的当前结果改为两轮，S1–S13 只把两轮同号的差距当作结论；`kb-commandstream-game-perf.md` 的最新读数改为 5 轮均值与极差；`docs/comparison.md` §1、§2、§4、“Friflo 的优势”与“适用场景”，以及 README 的两处定性结论同步。
- 推翻：2026-12-02 单轮的“Friflo 在 S8 领先”不再成立（两轮 −3% / 0%，持平）。12-02 的 S3、S7、S8、S11 幅度不再引用。
- 明确跳过：S14–S16 两轮不一致（Friflo S14 为 22,096 / 13,994；MiniArch S16 为 33,429 / 16,221），本轮不作跨库结论。`GameTickSim.Perf`（2026-07 数据）未重跑。
- 验证：三个 harness 均以 `-c Release` 运行，exit 0。文档改动不改 `src/`，按 AGENTS §5a 不跑 HeroComing 门禁。原始日志在本地 `artifacts/perf-20261206/`（gitignored）。

## 2026-12-05 可读性清理（分支 `refactor/hot-path-cleanup`，未提交）

- 目标：在不降低性能的前提下让写法更干净；性能优先，任何变慢的改动都还原。细节与数字见 `kb-command-stream.md` “2026-12-05 可读性清理”。
- 保留：CommandStream 冷路径清理（tracked slot 最大值字段、resolve map 池、四个单调用方 helper 并入调用方、Set-location 缓存方法的恒等参数）；死代码 `MaskBuilder.TrySet` 及其 3 个测试；`FrameDelta` 写入期两遍预算检查合一、三处相同 throw 合一；DEBUG 结构变更 scope 去掉四处 `#if DEBUG try/finally`；Archetype 重复的 `[SkipLocalsInit]`。
- 热路径简化同时变快：Replay Create 去掉只写的 `sizes` 暂存；`OpDecoder` 不再逐 op 计数（上限留在 `Deserialize` 与 writer）；`_pendingBatch` 去掉 -1 哨兵，`Destroy` 取消 pending 时不再查第二遍。create 类帧 Replay −5%、Submit −3..5%，Hero 持平略升。新增 `Existing_entity_inside_the_pending_id_range_is_not_a_pending_batch`。
- 否决并还原：`ReplayCore` 的四种可读性重构（+5% 到 +13%）；`GetOrCreateArchetype` 内部推算 mask（createrr Submit +5%）。
- 测量方法改为固定核交错 A/B（`kb-perf-harnesses.md` 坑点）。byte oracle 参考在版本号变化后要重生成：`CanonicalChecksum` 含 AQN，8.0.0 → 8.1.0 时 checksum 全变（`kb-snapshot-persistence.md` 坑点）。
- 验证：Release/Debug 全量测试、byte oracle（4800 帧与 HEAD 相同）、soak、lockstep soak、BulletLockstep slice 2–9 通过；官方 Hero 门禁与 HEAD 交错 5 轮全部 OK，Attack 中位数 1583 vs 1525、Movement 2510 vs 2451 rounds/s。

## 2026-12-02 发布 MiniArch 8.1.0

- `CHANGELOG.md` 的 Unreleased（`perf/framedelta-decoder` 合并 `7cf8910` 与 `perf/submit-hotspots` 合并 `cdfd058`）全部作为 **8.1.0** 发布：性能改进和 3 个修复，公共 API 与 wire 格式不变，所以升次版本。下面几条里的“未推送、未发版 / Unreleased”状态到此为止。
- 流程同 8.0.0：`release: prepare` 提交、annotated tag `v8.1.0`、`tools/scripts/pack.ps1` 打包到本地源 `artifacts/nuget`，不推 nuget.org。

## 2026-12-02 第三轮：全库调研后的候选（分支 `perf/submit-hotspots`）

- 范围与状态：所有者给出新目标“持续优化 miniarch，直到没有什么可以继续优化，过大复杂度换较少收益的方案要拒绝”，并要求机器被占用时派只读子 agent（最多 3 个）调研、回来后由主线程亲自挑点实测。第二轮已提交为 `7b9964b`；本轮接着落在同一分支（`c724719`、`bed6990`）。所有者说“合并”后以 `--no-ff` 合入 main 为 `cdfd058`（分支头 `bed6990`），未推送、未发版（CHANGELOG 仍记在 Unreleased）。
- 改了什么（数字见 `kb-command-stream.md`“第三轮”）：`CopyRowAcrossEdge` 每行解析一次 chunk 并强制内联、`KillEntityRecords` 局部变量化、Replay Create 4 槽原型缓存、`Validate` 热路径局部状态 + (type, size) 去重、`Validate` 四个集合合成一张状态表。
- 明确否决（实测，已还原）：物化按行解析、手写 `Entity.Equals`、`EnsureRefreshed` 移出内联、Add 跳过已有检查、`ComponentBucketQuery` 循环上界；另有 7 项评估后不做，理由同页。
- 验证：见模块页。

## 2026-12-02 Submit 热点第二轮（分支 `perf/submit-hotspots`）

- 范围与状态：所有者说“Merge into main”后，`perf/framedelta-decoder` 合入 main（`7cf8910`），目标“整理到不再有收益为止”仍未达成：剩余热点当时没量过。从 main 拉出 `perf/submit-hotspots` 继续，未合入、未推送。
- 为什么：重新采样当前 main 的 Hero Attack，Submit 约 39%，前几项是 `ApplyMixed`、物化、没内联的 `Add`、`FindBatchComponent`、`RemoveAt`。
- 改了什么（数字见 `kb-command-stream.md`“Submit 热点第二轮”）：pending batch 类型位图（Add 跳过链查找）、计划内联扫描不重排、`CopyRowAcrossEdge` 单循环、Submit 的 Destroy 推迟行拷贝（`World.DestroyEachIfAlive`，结果与逐个删除相同）、5 个 batch 并行数组合成 `Batch` 结构体数组。Hero Attack-only 约 1469 → 1646 rounds/s。
- 明确否决（实测，已还原）：Submit 直接用 `World.Destroy(span)`（改变存活行布局）、物化合成一遍、全 Add store 推迟补洞、`AddEntity` 内联快路径。
- 验证：见模块页。

## 2026-12-01 FrameDelta 解码器 / Validate 重写 + ReplayCore 重排（Unreleased）

- 范围与状态：分支 `perf/framedelta-decoder`，基于 `main` `d2cb715`，所有者说“搞定提交”后作为一个提交落在该分支；之后续二～续四各一个提交。所有者说“Merge into main”后以 `--no-ff` 合并为 `7cf8910`（分支头 `d05eb01`），未推送、未发版（CHANGELOG 仍记在 Unreleased）。所有者先要求“先重写解码器”，再给出目标“把 commandstream 代码整理到不再有收益为止”。
- 为什么：11-30 分段 lab 显示 Replay 慢的大头是解码扫描（约 13 ns/op），`Validate` 比 Replay 还慢且创建帧每次分配约 958 KB。
- 改了什么（数字、做法与 JIT 坑点见 `kb-command-stream.md`“2026-12-01 解码器 / 编码器 / Validate / Clone 重写之后”）：
  - 解码器：局部游标、≤4 字节 varint 展开快路径、按值收 `pos` 的静态慢路径、throw helper、扫描移出 `try`。
  - 编码器：`BeginOperation`/`WriteVarintAt` 内联快路径；Add/Set 合并为 `AddComponentData`，其余写入器 `NoInlining`。
  - `Validate`：集合 `[ThreadStatic]` 复用、Add/Set/Remove 内联热路径、`ComponentSizeCache.TryGetSize` 按 id 数组。
  - Clone：删除 `ComponentMerger`，store 条目经 `OverlayEntityEntries` 直接叠到 clone 链。
  - ReplayCore 重排（同日续，见 `kb-command-stream.md` “2026-12-01 ReplayCore 重排”）：小热循环 + 不内联的 handler、Set 列缓存、Create 原型复用与一次解完组件头、`WriteComponentRaw` 用 `CopySmall`、free-list 尾部快路径。Replay 比 main 快 53–60%（Add/Remove 13%）。
  - 修复早已存在的越界读：未校验 delta 声明尺寸偏小时，Replay 拷贝会读过 delta 末尾（3 个 `BUG_` 测试，见 `kb-code-review-findings.md`）。
- 明确跳过：两遍式批量 Replay。重排后剩余差距主要是解码本身；两遍式原型（连续 Set 先解码进 run 缓冲再批量施加，两种缓冲布局）实测慢 43–56%，已还原（`kb-design-rationale.md` §4）。上午认为“连续 Set run 缓存列查找无收益”，循环重排后被推翻（快 15%，已采用）。`AlignCancelledBatchFreeListOrder` 与 Set 行位置缓存经复核保留（`kb-code-review-findings.md`）。
- 对抗审阅：5 个维度（解码器、编码器、Validate、Clone/store、遗留物）各一个只读审阅，每条发现再由独立 agent 尝试反驳。7 条全部属实且均为低严重度，已在同批修掉：`ThrowComponentSizeMismatch` 二次查找导致的竞态消息（见 `kb-code-review-findings.md` 2026-12-01 段）、两个死 `using System.Buffers`、三处 KB 仍写着已删的 merger、CHANGELOG 零分配说法补上例外。另外 `WriteBatchComponent` 补上 `AggressiveInlining`，让录制路径 `WritePendingComponent` 保持拆分前的内联形态。
- 续二（同日）：直接测量施加半边（decode-only 45 µs，施加 23 µs），Set 基址提升后 Set Replay 快约 8%（9 轮中位数 72.4 → 66.7 µs）。所有者批准后提交为 `836370e`，见 `kb-command-stream.md`“施加半边直接测量与 Set 基址提升”。
- 续三（同日，所有者要求“提交到 perf/framedelta-decoder，然后继续 CommandStream.cs、Record、Pending、ComponentStore、Submit 这五个文件”）：编码侧 `SnapshotInto` 创建帧快 42–60%（`ComponentSlice` 去掉冗余 `byte[]`、倒填、`CopySmall`、静态 varint 写入器），Set 帧约 4%；独立只读审阅五个文件，修 2 个真 bug（DEBUG epoch 让多 deferred stream 在 Debug 下丢命令；`_submitEpoch` 过度同步让 `Submit` 在外来释放后物化幽灵行，各有 `BUG_` 测试），删约 180 行重复或死代码（含 `ApplySetOnly*`）。清理第一版让 Hero Attack 慢约 4%，原因是录制路径内联预算，`TryGetDeferredBatch` 标 `NoInlining` 后剩约 1%（噪声内）。细节见 `kb-command-stream.md`“编码侧（SnapshotInto）与五文件清理”、`kb-code-review-findings.md` 2026-12-01 epoch 段。
- 续四（同日，目标仍是“整理到不再有收益为止”）：Hero Attack 采样里 `Submit` 约占 45%，于是改 Submit 物化。结构迁移按边拷贝行（`CopyRowAcrossEdge` 取代 `CopySharedComponentsFrom`，列号由调用方给出、不再逐列按类型查找）；pending 物化用 4 个 MRU 计划（链上类型精确序列 → 原型与列号）取代 homogeneous run 探测，删掉 CommandStream 自己的 mask cache、`MaterializePending`、World 的两个 raw 物化入口。create 类 Submit 快 21–55%，Hero Attack +10%，源码净减 104 行。数字、内联坑与验证见 `kb-command-stream.md`“同日续四”。
- 验证（最终批次）：byte oracle 4800 帧 0 差异；Release/Debug 构建 0 警告；测试 Release 1063 + 2、Debug 1076 通过；soak（seed 111 2 万帧、sweep 20、determinism）、lockstep soak（seed 111 1 万帧、sweep 10、determinism）、BulletLockstep slice 2–9 均通过；两轮对抗审阅（解码/Validate 批 7 条已修，ReplayCore 批 0 条）；Hero 门禁与 main 交错 3 轮无回退（Movement 中位数 2523 vs 2409，Attack 1419 vs 1404）。

## 2026-11-30 重新发布 MiniArch 8.0.0（覆盖原 8.0.0）

- 所有者要求“发版本8，把之前的覆盖了”：CommandStream 第二轮简化（下一条）以 merge commit `22e7705` 合入 `main`，并入 **8.0.0**，不另起版本号。**supersedes**：下一条的“未发版”状态，以及“发布 MiniArch 8.0.0”条目中 tag 指向 `dd3fd74` 的事实。
- `CHANGELOG.md`：Unreleased 的四条并入 8.0.0；8.0.0 中两条已失效的 async 条目（slot hand-off 清理、await 规则）删除，因为同一版本已删除 async API。
- annotated tag `v8.0.0` 改为指向本次 `release: re-cut MiniArch 8.0.0` 提交，强制更新 origin 上的同名 tag。`tools/scripts/pack.ps1` 覆盖本地源 `artifacts/nuget` 中的 `MiniArch.8.0.0.nupkg`/`.snupkg`，并清掉全局缓存 `~/.nuget/packages/miniarch/8.0.0`，否则已 restore 过的项目会继续用旧包。
- 已拿到旧 8.0.0 的使用方须清缓存后重新 restore；同一版本号对应过两份内容，排查时以 tag 指向的提交为准。

## 2026-11-30 CommandStream 第二轮简化（未发版，仍算 8.x Unreleased）

- 范围与状态：分支 `refactor/commandstream-simplify`，基于 `dd3fd74`。所有者要求“删！不过按版本8来算，不升版本”，所以 Breaking 记在 `CHANGELOG.md` 的 `## Unreleased` 下，不改 `VersionPrefix`。
- 为什么：从设计目的重新审视 CommandStream 后，三段帧表示（pending 链 / typed store / destroy）本身是对的，复杂度来自外挂：async submit+snapshot 及其 `FrozenState` 双缓冲、为 async 存在的整帧预算预检（sink 抽象、上界估算、placeholder 最大宽度计费）、五处各自做的 last-wins 去重。
- 改了什么（详见 `kb-command-stream.md`）：
  - 删除 `SubmitAndSnapshotAsync`/`SubmitAndSnapshotIntoAsync`、`FrozenState`；帧状态直接是 `CommandStream` 字段。权威 host 改为 `SnapshotInto` + `Submit`。
  - 删除 FrameDelta 预算预检，改为每个 `Add*` 写前整条 op 检查一次；超预算 `SnapshotInto` 让 target 变空。
  - pending 实体的组件在录制时折叠（每类型一个节点），删除 `DeduplicateBatchChain`、`HasNewerEffectiveComponentType`、`SortAndDeduplicateComponents`、`BatchedComponent.Removed`。
  - 设计取舍记在 `kb-design-rationale.md` §2.12 / §3.14 / §4，测试退役与改名记在 `kb-code-review-findings.md`。
- 明确跳过：第二步“Replay 复用 Submit 的批量 apply”留待数据决定。“Submit 直接 Replay 自己的 delta”已否决（慢 4–5 倍）。
- 验证：
  - 字节 oracle（4800 个随机帧，real-id 与 deferred 两种模式）：Snapshot 字节与重构前逐字节相同，Submit/Replay checksum 0 处不一致。
  - 全量测试 1060/1060。
  - soak（seed 111 2 万帧、sweep 20、determinism）、lockstep soak（seed 111 1 万帧、sweep 10、determinism）、BulletLockstep slice 2–9 均通过。
  - Hero 门禁通过；交错 A/B 无回退，创建帧快 13–53%，编码快 23–41%，数据见 `kb-command-stream.md`“2026-11-30 第二轮简化 A/B”。

## 2026-11-30 发布 MiniArch 8.0.0

- 审阅分支 `review/core-optimizations-20261130` 以 merge commit `a31f188` 合入 `main`，三轮审阅（wave 1、wave 2/3 及合并后最终审阅）的全部改动作为 **8.0.0** 发布：大量 Breaking（见 `CHANGELOG.md` 8.0.0），所以升主版本。
- 发布流程沿用 7.x：`release: prepare` 提交改 `src/MiniArch/MiniArch.csproj` 的 `VersionPrefix` 并在 `CHANGELOG.md` 的 Unreleased 下切出版本标题；annotated tag `v8.0.0`；`tools/scripts/pack.ps1` 打包到本地源 `artifacts/nuget`（NuGet 源名 `Local MiniArch`），不推 nuget.org；`main` 与 tag 推到 origin。
- `main` 的 CHANGELOG 补上了只在 `release/7.2.1` 分支上的 7.2.1（repack）条目；`main` 上的 `VersionPrefix` 此前一直停在 7.2.0。

## 2026-11-30 审阅改写 wave 2/3：一种 chunk 表示 + 测试/工具与仓库对齐

- **范围与状态**：`354f9ad..c5469c1`。wave 2 lane ENTITY-STORAGE-REPRESENTATION（`3111d75`..`07308b4`，合并 `16a7166`）与 wave 3 lane TESTS-TOOLS-DOCS（`d16dd55`..`9072cdd`，合并 `c5469c1`）。合并 `c5469c1` 解决了 5 处冲突，并把 `PublicApiBaseline.txt` 的 `World` 构造函数行重生成为 `initialArchetypeCapacity`。设计取舍见 `kb-design-rationale.md` §2.12，回归测试索引见 `kb-code-review-findings.md` "2026-11-30 审阅改写 wave 2/3"。
- **为什么改**：口径同 wave 1，冗余表示本身就是成本。wave 2 收掉"flat 与 chunked 两种实体存储表示"及其派生缓存；wave 3 让测试、工具和文档只描述仓库里真实存在、能复现的东西。
- **wave 2 存储表示**（`kb-chunk-storage.md`）：
  - flat 存储就是 chunk 0，两种模式下全局行 r 都在 chunk `r >> shift`。`ChunkView` 只存 chunk index（恒 ≥ 0），`NonChunkedSegmentIndex`/`NonChunkedShape` 删除。chunk API 是 `ChunkCount`/`GetChunk`/`GetChunkRowCount`/`GetChunkEntities`/`GetChunkComponentSpan`。
  - 晋升零拷贝：`PromoteToChunked` 先把 flat 长到 `segCap`，再把同一对数组当作 segment 0。这**显式推翻**了"晋升不得把 flat 数组包成 segment 0（统一拷贝路径）"的旧决策；`ConvertToChunked`/`AssertConvertedInvariants` 删除。
  - 冷路径只写一份：`CopyRows`（`GrowFlat`、`CopyRowsFrom`、packed backup 的拷贝与恢复）、`CopyRow`（`CompactRemoveRows`、`World.Clone(Entity)`）、单循环 `CompactRemoveRows`、单一对齐布局 `ComputeColumnLayout`（packed backup 就是 Count 行的 chunk）。`RemoveAt` 的 flat/chunked 两半保留（热路径）。
  - 删除 chunked 平坦实体缓存（4 个字段、generation、锁和全部失效点）以及 `Archetype.GetEntities`/`GetEntityStorageUnsafe`。QueryEnumerator（`MoveNextChunk`）、两种 OrderBy、`World.Destroy(in QueryDescription)`、`WorldClone`、`WorldValidator` 都改为按 chunk 读。
- **wave 2 Query**（`kb-query-invalidation.md`、`kb-core-ecs.md`）：
  - 视图失效只看 `Archetype.ChunkCount`（`_archetypeChunkCounts` 最后用 `Volatile.Write` 发布）；`EnsureRefreshed` 开头在 Debug 下断言无借用期结构变更。
  - 删除 `QueryCache.Create`、`MatchedArchetypes`、`_exact` 重复字段与 `QueryComponentSet` 相等成员；`Matches` 改 private；`GetAdvancedQuery` 改名 `GetOrCreateQueryCache`。公开面删除 `Query.Advanced`、`Query.RefreshCount`、`QueryDescription.RequiredTypes`/`ExcludedTypes`/`AnyTypes`，`IsExact` 改 internal。
  - `OrderByComponent` 相等键按 `Entity.Id` 排（修两个 `BUG_`），用 pooled `ComponentSortEntry<T>` + `Span.Sort`，重复枚举零分配；删除 `IComparer` 重载、两个 `OrderByComponentDescending` 与 `ComparisonCache`（降序 = 反转 comparison）。`OrderByEntityId` 的缓存改为按数组长度 + fingerprint 校验（删除 `EntityIdSortCache.Count`），未命中时分配，不走 ArrayPool。
  - `ChunkView.TryGetSpan<T>` 取代公开的 `TryGetComponentIndex<T>` + `UnsafeGetComponentSpanAt<T>`；`GetSpan<T>` 在 Release 两种存储模式都抛 `IndexOutOfRangeException`（flat 原来抛 `ArgumentException`）。
- **wave 2 其他**：
  - `World(chunkCapacity)` 改名 `initialArchetypeCapacity`：它只决定新原型预分配的行数，chunk 大小由组件尺寸决定。`MaxChunkCapacity` → `MaxInitialArchetypeCapacity`，错误消息同步改；v5 header 字段的位置和字节不变（`kb-snapshot-persistence.md`）。
  - 追加型缓冲共用 `ArrayGrowth.EnsureLength`/`NextLength`（倍增、最小长度、`Array.MaxLength` 上限），取代 `CommandStream.EnsureCapacity<T>` 与 `0x7FFFFFC7`/`0x40000000`/maxArray 等常量；精确尺寸缓冲、`FrameDelta`、`FrameLookup` rehash、Archetype 存储刻意不走它（`kb-memory-safety-hardening.md`）。
  - `RemoveBoxed` 改名 `RemoveComponent`；测试不再用反射钉私有字段名（X59 的 lane 内部分）。
- **wave 3 测试**（`kb-test-workflow.md`）：
  - API 哨兵记录公开构造函数（`BUG_PublicApi_surface_records_public_constructors`），baseline 多 8 行 `Constructor:`。
  - `MiniArch.Tests` 只引用 `src/MiniArch`；随工具一起删除 `ThroughputRunnerTests`、`QueryProfilingRunnerTests`、`ComplexQueryBenchmarkScenarioTests`、`CommandBufferParityTests`、`CommandBufferGamePerfTests`、`IntMathTests`。**接受的覆盖损失**：runner 参数解析、`Isqrt` 抽样检查、CommandBuffer 跨实现 oracle。
  - Watch 测试合并为 `UserApi/ChangeWatchTests` 与 `UserApi/TransitionWatchTests`（99 → 62 个测试，`BUG_` 名全部保留）；FrameDelta 测试辅助收成一个 `Ops()` 投影；未经 Validate 的超大 id Replay 测试只钉内存安全；`HeroPipeline.Tests` 只剩 pipeline 代码与 `ActionOwnerTests`。
- **wave 3 工具与文档**（`kb-perf-harnesses.md`、`kb-repo-overview.md`、`kb-throughput-workflow.md`）：
  - 删除 `tools/perf/PhaseProfile`、`CommandBuffer.Perf`、`Throughput.Perf`、`QueryInvalidation.Perf`、`tests/MiniArch.Benchmarks/SetTrackingBenchmark.cs`、HeroPipeline 的 `PipelineBenchmarkTests`，以及 throughput 的两个 EachSpan workload 和 `IThroughputCase.WarmUp`；`src/MiniArch` 的 IVT 不再授予 HeroComing.Perf、GameTickSim.Perf 与两个已删工具，`SharedInfrastructure` 不再授予 `MiniArch.Tests`。各自的替代工具见 `kb-perf-harnesses.md` "已删除的 harness"。
  - `miniArch.sln` 收进全部 21 个被跟踪 csproj（含两个 soak，推翻 `kb-lockstep-soak.md` 的"不加进 sln"），`tools/scripts/build.ps1` 发现漏项即失败。
  - `deadcode.ps1` 重写为无参数单遍扫描、不再需要 ripgrep 和 `/warnaserror` 重建：`Directory.Build.props` 的 IDE0051/IDE0052 已让普通构建对未用 private 成员报错。
  - 删除 `docs/audits`、`docs/benchmarks` 和 docs 里仓库内无 harness 能复现的数字；15 场景（`FrifloGameScenarios.Perf`）的跨库数字只在 `kb-ecs-comparison.md`。`docs/comparison.md` §1（`CommandBufferGame.Perf` 稳态 vs Friflo）与 §4（`S10Simd.Perf` BDN 矩阵 vs Friflo/Arch）仍各自保存跨库数字。
  - `.gitignore` 不再隐藏被跟踪文件（删掉匹配 `Directory.Build.props/.targets`、`tools/scripts/*.ps1`、`benchmarks/` 的规则），新增 `profiles/`。
  - 两个 ValueLab 改用 `CreateEmpty`，wave 1 记下的 CS1501 已修（`3f7b9e5`）。
- **推翻 2026-10-15 "仍成立但不改"**（wave 1 留给本轮的部分）：`EntityIdSortCache.Count` 与 QueryCache `_exact` 重复已删除。按同一口径（删冗余本身算收益）还删了 `QueryComponentSet` 相等成员、`CommandStream.EnsureCapacity<T>`、maxArray 常量和数组上限魔数（统一为 `ArrayGrowth`）。`QueryComponentSet` 的去重保留，`Count` 因测试使用保留。
- **明确跳过（含理由）**：
  - X06 删除顺序版 `ForEachChunk`：所有者决定跳过，它与 `ForEachChunkParallel` 成对。
  - X36(b) `ComponentStore` Set-apply 循环只缓存 `(arch, colIdx)`、删除 `SetComponentAtFlat`/`GetColumnByteOffset`：这是 Hero Movement 走的 CommandStream Set 热路径，改动会每行多一个分支和一次偏移读取，lane 内不能测性能，留给主会话用 `CommandBufferGame.Perf` 与 Hero 门禁衡量后再定。
  - X36 合并 `RemoveAt`：结构 Remove/Destroy 热路径，热路径规则不许加分支。
  - X35(A) 与 X12 的 `FrameDelta.HasEntity`/`EntitySlot.HasValue`：wave 1 已完成。
  - X28 改名 `GetRecordFast`：wave 1 的 XML 已写明真实合同，改名无收益。
  - X49 的非追加型尺寸：精确尺寸缓冲、`FrameDelta`（禁改区）、`FrameLookup` rehash、Archetype 存储与段数组、`_destroyRowMarks` 刻意不动。
  - X59 的其余部分：`QueryBenchmarks` 仍走 internal `QueryCache.GetArchetypeSpan`，改成公开路径会改变测得数字，需要单独测量；其余反射式 scratch 测试不在该发现范围内。
  - X56 第 2 步：删除 HeroPipeline 的 `Trigger*`/`TurnSerial*` 值类型会平移组件 id，必须配 Hero 门禁单独做。
  - X54 可选搬迁（runner 搬进 `MiniArch.Benchmarks`、GameTick 场景搬进 GameTickSim）与 X51 可选部分（共享 TransitionRecorder、改名 `ChangeTrackingSnapshotTests`）：没做；`SharedInfrastructure` 现在只服务 `MiniArch.Benchmarks` 与 GameTickSim，两边内容不相交。
  - X61 的一部分：主 checkout 里未跟踪的 `tools/scripts/add_chunked_asserts.ps1` 没删，因为删除不可撤销，归所有者决定；`tools/scripts/*.ps1` 的忽略规则去掉后它会显示为 untracked。
  - 提交粒度：存储表示与 OrderBy 一起落在 `3111d75`，因为 `OrderByComponent` 的枚举器必须在删除平坦缓存的同一改动里改为按 chunk 读。
- **wave 2/3 的 perf A/B（2026-11-30，Release，354f9ad vs 合并后，两轮交替取均值，噪声 ±15–20%）：** Hero Movement 2290→2392（+4%）、Attack 1277→1348（+6%），门禁 2351/1329 通过；FrifloGameScenarios S11 随机访问 11605→13034（+12%）、S13 碎片化查询 27654→30028（+9%）、S3 11162→11708、S5 23450→24337，S1 纯迭代复测两轮持平（17076 vs 16968、19528 vs 19203）；CommandBufferGame 主场景 4231→4458、HeroLight 425k→493k；DestroyMany 稀疏 4/50000 从 2.4 µs、108 B/op 降到 0.4 µs、0 B（删掉平坦实体缓存的收益），批量 Destroy(query) 持平；RollbackState 100k 持平，**1k/3 archetype capture+restore 2.0→2.3 µs**：统一 chunk 拷贝路径后每个 archetype 每次 capture/restore 约多 50 ns 固定开销，随行数摊薄；为它恢复 flat 专用分支等于把删掉的重复实现加回来，接受。所有场景稳态 0 GC。Soak `--sweep 32 --frames 100000` 32/32 PASS，LockstepSoak `--sweep 8 --hosts 4` 8/8 PASS，BulletLockstep slice 2–9 全 PASS。
- **lane 内验证**（各 lane 的 HEAD，合并后的全量测试与门禁由主会话记录）：wave 2 `07308b4` Release 1171/1171、Debug 1184/1184、HeroPipeline.Tests 7/7，`miniArch.sln` 0 警告；wave 3 `9072cdd` Release 1079、Debug 1094、HeroPipeline.Tests 2，sln 21 个项目 0 警告。两个 lane 都没跑 perf 工具和 Hero 门禁。已知间歇失败 `ParallelQueryAllocationTests` route 2 在 wave 2 出现过一次，单独重跑通过，按 `kb-test-workflow.md` 处理。
- **仍未修的代码内过时注释**（不在 KB 范围）：`src/MiniArch/Core/EntityRecord.cs` 与 `ArchetypeTests` 的注释仍写 `GetSegmentAndLocal`（现为 `GetChunkAndLocal`）；`V5FormatSentinelTests.cs` 的 "7 rows over two segments" 注释自 wave 1 起就不成立（golden 常量本身正确）。
- **合并后最终审阅（2026-11-30）**：回归索引见 `kb-code-review-findings.md` "2026-11-30 wave 2/3 合并后的最终审阅"。
  - 两个真 bug：`OrderByComponent<T>` 因**空**原型缺 `T` 而抛（host 抛、Load 结果或副本不抛），改为只看非空原型；池化的 Submit resolve map 与 Replay placeholder map 每帧按峰值长度填哨兵（早已存在，1M create 刷怪波后 Submit 约 137 µs、Replay 约 448 µs），改为只重置、只读本帧前缀。
  - 知识库更正：非空 chunk 行数序列是**当前**行数与段容量的纯函数（`GetChunkRowCount`），只有空尾段个数取决于峰值，推翻"只取决于峰值行数"的说法（`kb-chunk-storage.md`、`kb-core-ecs.md`、`kb-architecture-review.md`、`kb-design-rationale.md`、`kb-code-review-findings.md`）；chunked span 批量删除的证据改指 `ChunkedRowMoveTests`（原引用的测试只传 5 个 handle，≤ `SmallDestroyThreshold` 走逐个 Destroy），坑点写进 `kb-test-workflow.md`。
  - 文档：`docs/examples.md` §4/§4b 的 handler 类型移到顶层语句之后、§19/§22 改用位置式 record（原写法 CS8803 / CS8340 不能编译），§19 不再称 `[StructLayout(LayoutKind.Sequential)]` 为必需（struct 默认即 Sequential），并写明字段图任意位置的 `LayoutKind.Auto` 都被拒；§9 改正 `resolveSlots` 指引（每个 stream 的 placeholder 都从 seq 0 编号，对 peer delta 传 `true` 会把本 stream 的 slot 绑到 peer 的实体并消耗登记），`EntitySlot` XML 与 `docs/api.md` 同步收窄；README 写出两个真实的 `World.Watch` 重载；`docs/api.md` World 表补上构造函数行。
  - 接受、不改：`OrderByComponent` 每次调用约 88 B（delegate），枚举零分配；`IntMathTests` 等删除的覆盖损失再次被提出，维持 `0acc31e` 的决定。

## 2026-11-30 审阅改写 wave 1：概念唯一收敛（四条 lane 已合并）

- **范围与状态**：`fd302c9..354f9ad`。四条 lane 已合并：`e44f542` STORAGE-CORE、`bca9770` COMMANDSTREAM、`246a62f` QUERY-READ、`759e7eb` PERSISTENCE；之后是审阅跟进 `99cb9fc`（chunk 布局对齐测试）和 `354f9ad`（R04 修复与残留命名）。wave 2（实体存储表示）与 wave 3（测试/工具/文档）不在本条范围，已合并，见上一条 "2026-11-30 审阅改写 wave 2/3"；本条里写的 `ConvertToChunked`、`chunkCapacity` 等名字是当时的名字。
- **为什么改**：所有者授权一次全量审阅改写。代码简化与概念唯一本身算收益；只要删掉的是冗余表示，就允许破坏公共 API，并在 `CHANGELOG.md` 写 Breaking。真 bug 一律先写失败的 `BUG_` 测试。各设计取舍见 `kb-design-rationale.md` §2.12，回归测试索引见 `kb-code-review-findings.md` "2026-11-30 审阅改写 wave 1"。
- **STORAGE-CORE**：flat 存储上限为一个段（ctor 夹到 `segCap`，`max(required, 2·cap) > segCap` 即晋升，`ConvertToChunked` 恒出一段），修好大 `chunkCapacity` 首个 Create 的 `OverflowException`，并让 Submit/Replay/Clone/Load 的非空 chunk 布局一致（`kb-chunk-storage.md`）。`TryGetLocation` + `RequireLocation` 成为唯一的存活判定，死实体报错合成一族；`MoveEntity` 合成一个；分配器操作归一个 owner，删除 `_entityIdLock`、`World.ReserveDeferredEntity()`、`_createArchetypeCacheGeneration`、`EntityAccessor.Set`、`Signature` 的 `IEnumerable`（`kb-core-ecs.md`）。
- **COMMANDSTREAM**：删除 `CreateMany`/`ICreateManyWriter` 与整套 group 机制；id 模式在构造时固定（`new CommandStream(world, deferredEntities: true)`），混合模式变得不可表示；Replay 拒绝 real-id 自回放；删除 `PreScanForCapacity`，Replay 按倍增增长；`Snapshot()` = `new FrameDelta()` + `SnapshotInto`；预算与写出共享 `VisitPendingEntities<TSink>`；Replay 在目标 cell 内解析 Entity 字段；`FromWire`/`HasEntity`/`EntitySlot.HasValue` 删除，`DeltaCount` → `OperationCount`（`kb-command-stream.md`、`kb-deferred-create-design.md`、`kb-memory-safety-hardening.md`）。
- **QUERY-READ**：`ForEachChunkParallel` 只剩按行分区一条路由（显式推翻 2026-10-10 的"保留原路由边界"，`kb-parallel-query.md`）；`FrameLookup` 键表负载 ≤ 0.5，hint 改为 distinct key 数（`kb-frame-read-models.md`）；值 watch 只剩 `ChangeWatch<TComponent,TValue,THandler>`，与 `TransitionWatch` 共用 `EntityVersionSet`（`kb-change-tracking.md`）；`ComponentBucketQuery` 删除 `TryGet`/`Count`。
- **PERSISTENCE**：先落 `V5FormatSentinelTests` 字节哨兵，再做依赖它的改动：v5 原型顺序委托给 World 的 `PublishArchetypeSnapshot`；checksum 只保留 `World.Checksum`/`CanonicalChecksum` 两个公开入口；`WorldDiff`/`WorldDigest` 改用 canonical 值语义（删除 `HashBuilder`）；嵌套 `LayoutKind.Auto` 在 Create/Add 处拒绝；validator 每个不变量一个 `ValidationCode`；删除 `WorldStats`/`GetStats`/`ArchetypeInfo`；`CaptureState` payload 按倍增增长（`kb-snapshot-persistence.md`、`kb-ecs-diagnostics.md`）。
- **推翻 2026-10-15 "仍成立但不改"清单**：本轮把删除死代码/重复代码本身算作收益，不再要求"独立收益证据"。已删除的有：`SetComponentAtTypedNoTrack`；零调用的 `AssertSegIdx`、`GetFlatReservedEntities` 和 `World.GetEntityVersion`；decode 路径的负长度守卫（`ReadVarint` 已保证非负）；`Signature` 的 `IEnumerable`/`CopyToArray`；`ComponentBucketQuery` ctor 手写的 `hasRequired` 循环（改为 `scope.With<T>()`）；`FrameLookup._capacity`。`EntityIdSortCache` 与 `QueryComponentSet` 两项归 wave 2。
- **"明确禁止的两类"同时改写**：
  - `FrameDelta.WriteDataUnsafe` 的内层 `Grow` **仍禁止删除**。
  - `WorldValidator` 的 null/`EntityCount` 检查**已被推翻**：`GetEntities()` 就是 `AsSpan(0, _count)`，`World.Archetypes` 不含 null，所以两者都是恒真式而非 fail-safe，`ArchetypeEntityCount` 与 `arch is null` 已删除。
  - `WorldSnapshot.BuildCanonicalLayout` **可以改，但字节不能变**：本轮删除了它多余的排序与不可达的重复签名检查，由 `V5FormatSentinelTests` 证明 Save/Checksum/CanonicalChecksum 字节不变。改 v5 字节、checksum 或 FrameDelta wire 格式仍然禁止。
- **明确跳过（含理由）**：
  - X01 合并 `Checksum`/`CanonicalChecksum`：二者是两个概念（rollback/lockstep 投影 vs 精确持久化状态），只把 "legacy" 措辞改成投影说法。
  - X17 重命名 `Snapshot`：`Compile → Snapshot` 是早先有意的改名。
  - X06 删除顺序版 `ForEachChunk`：它与 `ForEachChunkParallel` 成对；OrderBy 部分归 wave 2。
  - X15 命名空间迁移：只做文档修正。
  - P6 进一步精简 `WorldValidator`：`[ThreadStatic]` scratch 是为 soak 每帧 Validate 的分配特意加的；`SlotCollision`/`DuplicateEntityId` 是公开 code，且符合"双向取证"规则，所以保留。只落了 X08 的结果形态。
  - P8 Load 只解析一遍：收益太窄。值字节必须在注册类型、建好 World 之后才能写入，第二遍无法消除；O(slots) 数组只会挪个位置；`SnapshotReader` 也没有 seek。
  - C8 只做一半：只统一了 pending 实体遍历（`BudgetSink`/`WriterSink`）。store 级 `AccumulateDeltaBudget`/`EmitToDelta` 和 Destroy 循环仍是两边各写一份直接循环：统一它们要在另一 lane 的区域旁加"非泛型虚方法转发到泛型实现"，循环本身漂移风险低，而且 lane 内测不了性能。
  - Q5 把 watch 绑定到 World：不做。保持不绑定，克隆/加载后的跨 World Diff 仍然有效；只补 XML 说明。
  - C3/C4 已被 X00（整体删除 CreateMany）/X04（构造时固定模式）取代。
- **所有者覆盖（2026-11-30，lane 启动后）**：`ComponentSchema.Export`/`Import` 及其用到的 codec 成员**保留**（X07 取消）。PERSISTENCE lane 的删除 `485e6fe` 已由 `eb9b703` 完整还原。
- **性能 A/B**（base `fd302c9` vs 合并后，Release，交替轮次，安静机器）。**轮间噪声 ±15–20%**，只认交替轮次中一致的差异：
  - Hero：Movement 均值 ~2023 → ~2107、Attack ~1105 → ~1143 轮/s，无退化；R04 修复后单轮门禁 Movement 2403 / Attack 1360（阈值 1642/997）。
  - `FrifloGameScenarios.Perf` 新增 S16-ParallelSkew：MiniArch 约 7.3k → 约 4×（按行分区）；S14 在噪声内不变，两者均 0 B 分配。
  - CommandBufferGame.Perf：MiniArch 相对 Friflo +6–14%。
  - GameTickSim Watch 场景：+5–48%。较早一次读数偏慢，是因为并发跑着审阅 workflow，安静重跑无退化。
  - `RollbackState.Perf`（7 次取最小，µs）：steady 100k capture+restore 200.4 → 172.9；回滚 + placeholder Replay（64 creates）10.5 → 6.8（另一次安静运行 9.9 → 5.6，Replay 不再 PreScan）；flat 60k 峰值 53.7 → 65.4、chunked 400k 峰值 429 → 471，都在噪声带内，安静重跑持平；全场景 0 分配。
  - `DestroyMany.Perf`：持平。
- **审阅发现的回归 R04（已在 `354f9ad` 修复）**：X03 让 `Snapshot()` 经由 `SnapshotInto` 预分配之后，复用的 `SnapshotInto` 目标每逢帧变大都会按精确 hint 重新分配。现在 `FrameDelta.EnsureCapacity` 与 `Grow` 共用倍增的 `Reallocate`（`BUG_reused_SnapshotInto_target_grows_geometrically`）。同一提交还修了在 `ProcessorCount == 1` 时失败的并行测试（R07）：回调次数改按行分区规则推导，见 `kb-test-workflow.md`。
- **已知间歇失败**：`ParallelQueryAllocationTests` route 2 零分配用例偶发数百字节分配（delegate 与 struct 两种变体都见过，基线同样复现）。**所有者 2026-11-30 决定不调查**，处理规则见 `kb-test-workflow.md`。另有既有构建失败：`tools/perf/ManagedEntityMap.ValueLab` 调用不存在的无参 `World.Create()`（CS1501，`fd302c9` 时已存在），本轮未碰（wave 3 `3f7b9e5` 已修，两个 ValueLab 都改用 `CreateEmpty`）。
- **知识库**：本次同步了当前状态页、`kb-code-review-findings.md`（新增 BUG/契约行、退役与改名行、非 bug 行）和 `CHANGELOG.md` Unreleased（Breaking 在前）。仍有代码内的过时 XML（`ValueCodec` 仍把嵌套 Auto 列为可存不可编码，`WorldStateSnapshot` 仍让人用 `WorldSnapshot` 算 checksum，`NextEntityVersion` 的调用顺序说明）需要在代码 lane 里修。

## 2026-11-30 审阅收尾：概念唯一与死分支清理

- **段内行数改为派生**：`Archetype.Segment` 删除 `Count`，`GetSegmentCount(i) = clamp(_count − i·segCap, 0, segCap)`；`AllocateRows` 的首个非满段扫描、`Capacity` 的逐段求和变为 O(1)；DEBUG 断言收窄为"段容量等长 + 段覆盖 `_count`"，错位状态（如 `seg0=5, seg1=3`）已无法表示。见 `kb-chunk-storage.md` §3.6。
- **破坏性 API 变更**：删除与 `World.Destroy(in QueryDescription)` 同实现的 `World.Clear(in QueryDescription)`（AGENTS.md "概念唯一"）。测试改为与逐个 Destroy 的 oracle 对照；`DestroyMany.Perf` 删除 Clear 对照段；`PublicApiBaseline.txt`、`docs/api.md`、`CHANGELOG.md` 同步。
- **内部冗余合并**：删除 `EntityInfo`（与 `EntityRecord` 同字段），`TryGetAliveRecord` 并入 `TryGetLocation(Entity, out EntityRecord)`。
- **死分支**：component store 的 placeholder 句柄分支、`CommandStream.Clear` 的 cancelled `TryReleaseReserved`、`PrepareStores` 的不短路 `&=` 均删除/改写；结论见 `kb-code-review-findings.md` 非 bug 表。
- **文档**：`EntityAccessor` XML 改指 `World.Access()`，删去 Watch 重构前的"旧值追踪"说明；`SubmitAndSnapshotAsync`/`IntoAsync` XML 写明"下一次调用前先 await，否则新建一整套 `FrozenState`"。
- **新登记风险**：`ParallelQueryAllocationTests` route 2 delegate 偶发 776 B，基线 `eba36f0` 同样 5/15 失败，与本轮无关；见 `kb-code-review-findings.md` "当前未修风险"。
- 验证：MiniArch.Tests Release 1137 / Debug 1152、HeroPipeline.Tests 7 全过（Release 首轮的一次失败即上条已登记的间歇失败，重跑通过）；Hero 门禁两轮 Movement 1726.7 / 2259.9、Attack 1216.5 / 1105.7（阈值 1642/997，两项反向摆动 ±15–20%，属机器噪声），内存 OK；`RollbackState.Perf` 全场景 0 B/frame（chunked peak 400k capture 214.5 µs，与上轮同量级）；`DestroyMany.Perf` 退出 0，query 两场景 12.85× / 9.55×；BulletLockstep slice 2–9 全 PASS。

## 2026-11-30 回滚路径修复：只拷活行 + 稳态零 GC

- 落地同日审阅中回滚路径的四项：`CaptureState` 只拷活行（flat/chunked 统一为一种 packed backup，删除 chunked 专用 backup 字段、`SourceCapacity`、`Archetype.TotalDataBytes/CopyDataTo/SetCount/GetSegmentRef/RebuildFlatEntities/ColumnByteOffsets`）；backup entry 按原型固定编号（修原型空/非空切换时的分配）；`RestoreState` 保留 placeholder map 数组（修回滚后 Replay 分配）；`RestoreState` 不再 O(slot) 重算 reserved。
- 新增 `tools/perf/RollbackState.Perf`（耗时 + 稳态分配门），因为 Hero 门禁与 soak 都不调用 Capture/Restore。改前→改后与门禁数据见 `kb-design-rationale.md` §4、`kb-perf-harnesses.md`。
- 验证：MiniArch.Tests Release 1137 / Debug 1152 全过，HeroPipeline.Tests 7 全过；Hero 门禁 Movement 2171.0 / Attack 1247.0（阈值 1642/997），内存 OK；BulletLockstep slice 3（回滚）/7（chunked）/9（Clone+回滚）PASS。回归测试见 `kb-code-review-findings.md` 2026-11-30 条。

## 2026-11-30 设计/核心代码优化审阅（只读，`src/` 未改）

- 范围：存储/Query/生命周期（主会话通读），CommandStream 与 FrameDelta/Snapshot/回滚（两个并行子审阅）。所有结论先核对 `kb-design-rationale.md` §2/§3 与 2026-10-15 "仍成立但不改"清单，已裁决项不重复。
- **推翻一条旧判断**：§3.13 的"`CaptureState` 整块 memcpy 已接近最优"隐含"拷贝量 ≈ 活数据"，实测为按容量拷贝（含 chunked 尾部空段），已在原文加注。
- **新增未修风险**：回滚路径两处违反稳态零 GC（Capture 在原型空/非空切换时分配；Restore 丢弃 placeholder map 致下一次 Replay 分配），见 `kb-code-review-findings.md` "当前未修风险"。
- **新增非 bug / 可删项**：Restore 的 reserved 重算、store 的 placeholder 句柄分支、`Clear` 的 cancelled release，见同页非 bug 表。
- **存储不变量精确化**：`kb-chunk-storage.md` §3.6 补"`seg[i].Count == clamp(_count − i·segCap, 0, segCap)`"，现有 DEBUG 断言比它弱。
- 有测量证据的优化候选汇总在 `kb-design-rationale.md` §4；实施任一项都要跑 Hero 门禁并另补 rollback/checksum/chunked-query 基准（`tools/perf` 目前没有 CaptureState 基准）。

## 2026-11-17 知识库维护：三组并行审计后的校准

本次只改 `.knowledge/`，未改 `src/`/`tests/`，因此不触发 Hero 门禁。修正按证据类型分组：

- **发布状态过期**：`kb-frame-read-models.md` 仍写 "Public API Gate: Conditional Hold / 暂不进入 `src/MiniArch/`"，但 `FrameLookup<TKey>` / `RowRef` / `IFrameKeySelector<TKey>` 已在同日 `26eaec3` 发布（`tests/MiniArch.Tests/PublicApiBaseline.txt` 有基线项）。改为“最小形态已发布”，保留被否决消费形态（DirectForEach / chunk-run / LinkedRow / DenseInt / EntityArray）的 No-Go 结论；`INDEX` 同步。
- **符号/路径名漂移**：`World.Replay` 已在 2026-07-04 改为 internal，多个页面仍以 `world.Replay(...)` / `World.TryResolvePlaceholder(...)` 举例。统一改为 `CommandStream.Replay(..., resolveSlots:)` 与 `Track()` / `EntitySlot`；`CommandStream.CreateMany.cs` 补进 owner 表；`CommandStreamGame.Perf` → 实际项目 `CommandBufferGame.Perf`；`AppendNewArchetypes` / `GetEntityStorage` / `GetComponentSpan` → `RebuildCache` / `GetEntityStorageUnsafe` / `GetFlatComponentSpan`；删除不存在的 `MigrationPlan` 行与死测试名 `Existing_entity_component_liveness_is_decided_when_the_stream_is_consumed`。
- **存储事实修正**：`kb-chunk-storage` 的段容量公式（`RoundUpToPowerOf2` + `ArrayMaxLength`/`MaxSegmentEntityCapacity` 夹取，无 16 下限）、行号映射（shift/mask 而非除法）、`EnsureRefreshed`（archetype 数变 → 全量 `RebuildCache`，不是增量追加）、`ChunkView.Count` 切片语义、`_flatEntitiesGeneration` 仅 chunked 递增；`kb-core-ecs` 的 `World.Reset`（已删）与 `chunk.Length`（不存在，应为 `Count`）。
- **B 编号**：`INDEX` / `kb-soak-test` 引用 "B7-B17"，但 findings 只标到 B16。B17（`CopyComponentsFromBatch` 扩容后继续写旧 buffer）仍以测试名存在于“仍生效的历史修复”表；补 **B17** 标签而不是把引用改成 B16，因为 `BUG_pending_clone_copies_from_resized_batch_buffer` 与 `CommandStream.CopyComponentsFromBatch` 都还在。
- **证据口径**：`kb-safety-proof` 的“当前复验快照（2026-10-11）”改为历史快照，说明它后来作为 7.1.0 发布，且 7.2.0 / HEAD 又有契约变化；`kb-determinism-proof` 把 259 seed 与 `--sweep 32` 分开叙述，测试数 13/9 改为 8/8（P5 不存在），行号改为符号定位；`kb-hero-pipeline-regression` 区分“登记 baseline 2052.7/1246.8”与“同窗口 A/B 实测 2092-2104/1261-1290”；`kb-perf-harnesses` 的 DestroyMany 补 0.65× 冷 span 底线并删 cascade 场景。
- **流程页**：`kb-test-workflow` 的 PublicApiSentinel 改为签入文件 baseline（无 `EmbeddedBaseline`），并注明 `benchmark.ps1` 默认注入 `--filter *`、不会进入 `command-buffer` 分派；`kb-hardening-roadmap` 加阅读边界横幅（M1-M9 已落地，正文行号/符号是 2026-07 快照）；`kb-glossary` padding 词条改为“字段 codec 忽略 padding”。
- **未改动的核对结论**：门禁阈值 1642/997 与登记 baseline 2052.7/1246.8 在多页一致；所有 `kb-*.md` 链接无悬空；`kb-repo-overview`、`kb-snapshot-persistence`、`kb-query-invalidation` 的事实抽查通过（仅修 query-invalidation 一处行号）。
- 维护规则：proof / roadmap 类页面优先写符号名，不把行号当长期事实；只有改动 `src/MiniArch` 或 `tests/HeroPipeline.Tests` 才需要重跑 `HeroComing.Perf --check-baseline`。

## 2026-10-15 简化审计在扁平化后重推导：核心代码保持原样

> **2026-11-30 已被部分推翻**：下文"仍成立但不改"清单与 `WorldValidator` null/`EntityCount` 禁令已被推翻，`BuildCanonicalLayout` 改为"可改但字节不能变"；`WriteDataUnsafe` 内层 `Grow` 仍禁止删除。见 §2026-11-30 审阅改写 wave 1；清单里的 `EntityIdSortCache.Count`/`_exact` 由 wave 2/3 删除。

- 2026-08-28 审计（`review/repo-simplify-20260828`）的 Runtime 与“派生状态”部分**在扁平化（393ca72）与 query cache 收敛（69d6eda）之后不能照搬**：它改的 `CommandStreamCore.*` 等文件已改名/拆分。逐项重推后只落地仓库外围与测试侧，`src/MiniArch` 未动。
- 已落地（非核心，`b9005b4`/`f06d0f1`）：24 个 csproj 的 `TargetFramework`/`ImplicitUsings`/`Nullable` 改由 `Directory.Build.props` 单点提供（`-t:Rebuild` 产物逐字节相同，0 IL 差异，免门禁）；`miniArch.sln` 删除重复 `perf` solution folder；`PublicApiSentinelTests` 删除 338 行内嵌 baseline（文件缺失改为显式失败，已用“破坏 baseline→失败”反向验证）；删零调用 `TestPipelineQueries.cs`、`IntSlotPorts.Empty`、`HexGeometry.Directions`。
- **重推后判定“仍成立但不改”的候选**（记录以免重复推导）：`SetComponentAtTypedNoTrack` 与 `SetComponentAtTyped` 函数体逐字相同（`Archetype.Storage.cs`，4 处调用）；`FrameDelta` 内层 `Grow` 与 `EnsureOperationCapacity` 重复；零调用 `AssertSegIdx`/`GetFlatReservedEntities`/`World.GetEntityVersion`；decode 路径 5 处不可达负长度守卫；`Signature` 的 `IEnumerable`/`CopyToArray` 宽接口；`ComponentBucketQuery` ctor 手工 `hasRequired` 循环（可用幂等 `scope.With<T>()` 替代）；`EntityIdSortCache.Count`/`_exact`/双 clear、`FrameLookup._capacity`、`WorldStateSnapshot.SourceCapacity`、`QueryComponentSet` 的 dedup。共同理由：全部在冷路径，或纯概念收敛而没有独立收益证据。
- **明确禁止的两类**：`FrameDelta.WriteDataUnsafe` 的内层 `Grow` 是 `Unsafe.CopyBlockUnaligned` 的安全网，删了会把“越界异常”变成未定义行为；`WorldValidator` 的 null/`EntityCount` 检查是 fail-safe 契约，`WorldSnapshot.BuildCanonicalLayout` 改即变 v5 canonical 字节。
- 将来若重启该审计：先核对上一条“仍成立但不改”项是否已有新证据（真实热点或可测收益），不要仅凭“代码重复”就动核心。
- 分支/临时状态清理：`review/repo-simplify-20260828` 已删除（有效部分已落地、否决部分见上）；`experiment/sort-cache-benchmark` **保留**——它的 harness 与实验数据只存在于该分支（`4522efa`），且其结论与今日 fingerprint 形态存在未解冲突，见 `kb-cache-optimization.md` 决策段；3 个陈旧 stash 已 drop。

## 2026-10-10 并行查询零分配校准

- 修复 `ForEachChunkParallel` 缓存 callback / struct 后仍有 closure 和 TPL 分发分配的问题；自然 owner 改为复用原生 ThreadPool 工作项的 `ParallelQueryRunner`，不新增公共 Job API。
- 统一 nested 的 0-worker 执行链，明确最后完成通知结束后才归还 lease；保留同步完成、异常后复用、ExecutionContext 与单 CPU 路由语义。
- 纠正“缓存 delegate 即整条并行路径零分配”“单 chunk 无并行空间”等旧知识。稳态边界、所有权与回归入口见 `kb-parallel-query.md`；真实 S14 分配字节及比较限制见 `kb-ecs-comparison.md`。
- Friflo 场景工具新增全进程 `Allocated B` 列，不再只凭 GC 次数判断分配。测量负载、依赖版本和 Hero baseline 未改。

## 2026-10-10 扁平实体、命令时间线与分配器状态收敛

- 当前 `World`/`CommandStream` 不再提供父子层级、级联销毁或子树克隆；普通 `Entity` 组件引用仍在。旧版历史记录（含本页下方 hierarchy 段）只描述当时实现，不是当前 API 指南。
- v5 保留关系计数字段但固定为 0；旧非零关系存档与旧关系 opcode 必须明确拒绝。需保留关系时先用旧版导出；迁移细节单一入口见 `kb-hierarchy-runtime.md`。
- typed apply 与 wire emit 保持独立路径、共用 prepared-frame 规则；live CreateMany group 统一前检。成功 Restore 推进命令时间线，旧帧消费拒绝、旧帧 Clear 安全；异步冻结数据仍可产出历史 delta。合同见 `kb-command-stream.md` 与 `kb-snapshot-persistence.md`。
- free-list 仅保留有序 id，record 是 version 唯一权威；销毁 scratch 按实际维度惰性扩容。见 `kb-core-ecs.md`。
- 修复复用 async frozen state 后旧 pending-map 索引越过逻辑计数的缺口，保留 Clone/Set 回归。最终证据统一见 `kb-safety-proof.md`；不把下方历史测试/性能数当作本轮结果。

## 2026-09-28 canonical 内容排除 empty archetype + RestoreState 不再作废 Create 缓存

- canonical v5 payload（`Save` 与 `ComputeCanonicalChecksum` 共用的 `WriteCanonicalWorld`）只收录 `EntityCount > 0` 的原型，schema table 也只收这些原型实际用到的组件类型。
  **supersedes** 下方 2026-09-02 条目中“完整状态包含 chunk capacity、slot table、empty archetypes、hierarchy 和 ordered free list”里的 empty archetypes 部分（那行保留为当时事实）。
- 后果：只差空原型（回退残留，或创建后销毁某种组合）的 World，其 canonical checksum 与 Save 字节与从未出现过该组合的 World 一致。仍严格观察 chunk capacity、全部 slot versions、hierarchy 与 ordered free list；query 迭代顺序不受影响（由签名排序决定）。
- 兼容性：旧 v5 payload（带空原型条目）仍可 Load；重存时规范化删除，**单向可读、原字节不保留**。
- `WorldDigest.PerArchetype` 的 key 改为非空原型的稠密 ordinal（0 起连续），`Total` 不再因前置空原型变化；仍对物理 row order 敏感。`PerComponent` 早已跳空。
- `World.RestoreState` 不再递增 `_createArchetypeCacheGeneration`：原型对象仍在 `_archetypes` 中，预热后“拍快照 → Create/Destroy → 退回 → 再 Create”稳态 0 分配；`World.Reset`（会清空 `_archetypes`）仍照常作废缓存。
- 回归测试：`WorldSnapshotTests` 7 个（omits_empty_archetypes / only_empty_archetypes_round_trip / returns_to_capture_value_after_rollback / ignore_created_then_destroyed_signature / 空原型独占的不支持 shape / legacy_v5 全空与混合活/空两种 payload）、`WorldDigestTests.Empty_archetype_does_not_shift_breakdown_keys_or_total`、`RestoreCreateArchetypeCacheTests` 3 个。
- 文档与知识页同步：`docs/api.md`、`README.md`、`CHANGELOG.md` 6.1.0、`kb-snapshot-persistence.md`、`kb-determinism-proof.md`、`kb-ecs-diagnostics.md`、`kb-core-ecs.md`、`kb-lockstep-playbook.md`、`kb-code-review-findings.md`。

## 2026-09-02 WorldSnapshot v5 字段级 canonical 持久化

- 破坏性删除 v3/v4 raw-memory snapshot reader/writer；公开入口不变，Load 只接受 v5。
- 新增内部按 `Type` 缓存的 immutable component plan：schema 与 wire 仅描述 non-static instance fields、nested unmanaged structs、fixed buffers 和 inline arrays；primitive 固定宽度 little-endian，bool 规范化为 0/1；CLR offset/padding/pack 不入协议。
- schema/archetype 顺序改用精确 `AssemblyQualifiedName` 与 schema index，不依赖 `ComponentType.Value`；fresh-process 测试证明不同注册顺序仍产生 byte-equal snapshot/checksum。
- `Save` 与 `CanonicalChecksum` 共用 `WriteCanonicalWorld`；前者输出 `P + CRC32(P)`，后者输出 `SHA256(P)`。完整状态包含 chunk capacity、slot table、empty archetypes、hierarchy 和 ordered free list。
- `Checksum()` 保留原 rollback/lockstep 投影，但 component values 也改为字段级编码；RestoreState parity 不再误用完整持久化 checksum。
- Load 先校验 CRC 和全部 schema/payload/order/length/duplicate/trailing 不变量，再注册 runtime ids/构造 World；失败释放部分 World。
- 更新 `kb-snapshot-persistence.md` 与 `kb-determinism-proof.md`，删除“清零 padding 即可安全 raw persistence”和“canonical 依赖注册顺序”的旧结论。

## 2026-08-29 删除并行 CommandStream 录制

- 删除 `ParallelCommandStream`、并行 typed-store merge/seal/lock 状态及 `ParallelRecord.Perf`。
- 删除只为共享两个 recorder 策略而存在的 `CommandStreamCore` public base；record 与 consume API 统一归属唯一的 `public sealed partial CommandStream`。
- 保留 async `FrozenState` ownership、单线程 Clone 完整虚拟状态语义、Entity resolver 与 Query 并行只读迭代。
- 同步公共 API 基线、测试、API/示例文档和相关知识页；历史 plans/audits 继续记录当时事实。

## 2026-07-19 Save archetype 排序违反 query 顺序契约 + Clone 跳过空 archetype

### 问题
`WorldSnapshot.Save` 的 `CollectPersistedArchetypes` 按 signature 排序+过滤空 archetype，导致：
- Save→Load 后 query 迭代顺序变为签名字典序（违反语义承诺）
- 空 archetype 丢失，影响未来实体创建的 query 顺序

### 修复（3 文件 + 3 测试 + 文档）
- `WorldClone.Clone`：不再跳过空 archetype（根因）
- `WorldSnapshot.CollectPersistedArchetypes`（Save）：去排序 + 去空过滤
- `WorldSnapshot.CollectChecksumArchetypes`（Checksum 用）：仅过滤空，不排序
- `CompareArchetypesBySignature` 删除（再无使用者）
- `kb-snapshot-persistence.md` + `kb-code-review-findings.md` + `kb-changelog.md` 更新
- 新增 `Save_load_preserves_archetype_creation_order`、`Save_load_preserves_empty_archetypes`、`Clone_preserves_empty_archetypes_and_their_creation_order`

### 验证
1046 全绿，snapshot/clone/checksum/order 全部回归通过。

### 2026-07-19 跟进：archetype 排序插入替代追加

将 `PublishArchetypeSnapshot` 从尾部追加改为按 signature 排序插入。根因：RestoreState 遗留的空 archetype 会因追加到末尾改变 query 顺序。排序插入使 archetype 顺序纯由签名决定，完全消除创建历史依赖。
- `World.QueryCache.cs`：`PublishArchetypeSnapshot` 排序插入 + `FindInsertIndex` 二分查找 + `CompareSignatures` 比较
- `QueryCache.cs`：`AppendNewArchetypes` 改为 `RebuildCache` 全量重建（archetype 创建是冷路径，全量扫描可接受）
- `QueryOrderingTests`：14 个测试已按签名顺序更新（从"创建顺序"升级为"签名顺序"）
- 性能门禁：Movement 1766.8 / Attack 1112.2，内存 OK
- 1048 全绿

## 2026-07-09 M6 — YAGNI / Dead Code Deletion Round

### 删除 15 行死代码

- **`Archetype.ContainsComponent(ComponentType)`**（`Core/Archetype.cs`，3 行）：零调用 internal wrapper 方法（底层 `TryGetComponentIndex` 仍存在，退化 0）。
- **`FrozenState.AssertWritable()` + `_isReadOnly`**（`Core/CommandStreamCore.cs`，12 行）：`#if DEBUG` 守卫的 internal 断言方法及字段，零调用；同时清理两处对应写入站（FrozenState 只写不读；`ComponentStore._isReadOnly` 保留）。
- **附带修复**：`TrickyEdgeCaseTests.DestructiveWatchHandler` 补 `ITransitionHandler` 实现（修复 pre-existing CS0315 build error）；`deadcode.ps1` `GetRelativePath` 添加 PowerShell fallback。
- **验证**：`dotnet build -c Release` 0 errors；`dotnet test -c Release` MiniArch.Tests 869 全 PASS + HeroPipeline.Tests 5 PASS；perf gate 豁免（§5a 死代码删除）。
- **无性能影响**：删除的代码都不在运行时热路径中；`ComponentStore._isReadOnly` 的 `Debug.Assert` 读不受影响。

## 2026-07-09 Watch API pull-event 模型重构

### 删除旧 Change Tracking 全部 API，替换为 Watch pull-event 模型

- **价值**：彻底消除旧架构的 world 侵入式设计（`SharedTrackerRegistry` 注册表、`IChangeQuery` transition dispatch、`ChangeTracker<T>` per-type 共享 tracker、`Set` 热路径的 registry 查询分支）。新模型 zero per-write cost，watch 不在 world 注册任何资源。同时消除「两套 value diff API（TrackValueChanges + CreateDenseValueDiff）」的冗余，统一为 `ChangeWatch` 一个入口。
- **删除文件**（零兼容 shim，旧 consumer 需迁移）：
  - `src/MiniArch/SharedValueChanges.cs`（旧 `SharedValueChanges<T>` 值变更 handle）
  - `src/MiniArch/TransitionLog.cs`（旧 `TransitionLog` 结构变更 log）
  - `src/MiniArch/Core/SharedTrackerRegistry.cs`（world-owned per-component tracker 注册表）
  - `src/MiniArch/Core/ChangeTracker.cs`（per-type change tracker，baseline + diff 扫描）
  - `src/MiniArch/Core/IChangeQuery.cs`（transition dispatch 内部接口）
  - `src/MiniArch/ChangeTracking/DenseValueDiff.cs`（旧 `DenseValueDiff` 显式 dense shadow diff）
  - `src/MiniArch/ChangeTracking/IValueProjector.cs`（旧 `IValueProjector` 接口）
  - `src/MiniArch/ChangeTracking/IValueChangeSink.cs`（旧 `IValueChangeSink` 接口）
  - `src/MiniArch/ValueChange.cs`（旧 `ValueChange<T>` 结构体）
  - `src/MiniArch/Transition.cs`（旧 `Transition` 结构体 + `TransitionCause` 枚举）
- **新增文件**：
  - `src/MiniArch/ChangeWatch.cs`：`ChangeWatch<TComponent, THandler>` 值变更 watch
  - `src/MiniArch/ChangeWatch.Projected.cs`：`ChangeWatch<TComponent, TValue, THandler>` 投影值变更 watch
  - `src/MiniArch/TransitionWatch.cs`：`TransitionWatch<THandler>` 结构变更 watch
  - `src/MiniArch/IChangeHandler.cs`：`IChangeHandler<TComponent>` / `IChangeHandler<TComponent, TValue>` 接口
  - `src/MiniArch/ITransitionHandler.cs`：`ITransitionHandler` 接口 + `TransitionKind` 枚举
  - `tools/perf/WatchApi.Perf`：Watch API 专项秒级吞吐/分配验证工具
- **新 API 入口**：
  - `World.Watch<TComponent, THandler>(QueryDescription?)` → `ChangeWatch`（值变更）
  - `World.Watch<TComponent, TValue, THandler>(QueryDescription?)` → 投影 `ChangeWatch`（投影值变更）
  - `World.Watch<THandler>(QueryDescription)` → `TransitionWatch`（结构变更）
- **语义差异**：
  - 旧：world-shared per-type 注册 + `Changes` 自动扫描与 buffer replay
  - 新：per-watch 独立 dense arrays + `Snapshot` 拍 baseline + `Diff` 两阶段（收集→回调）
  - 旧：`TrackValueChanges`/`CreateDenseValueDiff` 两个独立入口
  - 新：单个 `Watch<TComponent, THandler>` 入口 + 可选投影 `Watch<TComponent, TValue, THandler>`
  - 旧：`TransitionLog` + `IChangeQuery.OnTransition` dispatch + `Clear()`
  - 新：`TransitionWatch` Snapshot/Diff id-based 集合对比 + Handler 回调；内部 membership 使用 dense epoch marks（`long[]` by entity id），64-bit epoch 不溢出，稳态零 per-Diff 分配
  - 旧：`Set`/`Add`/`Remove` 热路径有 registry 查询分支
  - 新：写入路径零 watch 成本
- **验证（2026-07-09）**：
  - Release build 通过（0 errors；仅 2 个既有 xUnit1031 warning）
  - Release tests 通过：MiniArch.Tests 837，HeroPipeline.Tests 5
  - 旧 API 残留搜索在 `src tests/MiniArch.Tests tests/MiniArch.Benchmarks tools/perf` 范围 0 hits
  - HeroComing.Perf 门禁通过（Movement 1984.0 ≥1642，Attack 1208.4 ≥997，memory OK；不更新 baseline）
  - WatchApi.Perf 秒级发布验证（10k entities，2s warmup + 5s measure）：ChangeWatch/Projected/TransitionWatch 全场景 `0 alloc/op`；TransitionWatch dense epoch nochange 11,137.5 ops/s，churn-1pct 7,447.8 ops/s
- **新增/更新文件**：`docs/api.md`、`docs/examples.md`、`.knowledge/kb-change-tracking.md`（全文重写）、`.knowledge/kb-design-rationale.md`（§2.11 更新）、`.knowledge/kb-hero-pipeline-regression.md`（删除 `--track-observer`/`--compare-old-value-tracking`）、`.knowledge/kb-command-stream.md`（pending entity 契约更新）、`.knowledge/INDEX.md`（描述更新）

## 2026-07-08 DenseValueDiff explicit shadow diff API

### 新增 World.CreateDenseValueDiff 显式密集 shadow diff

- **价值**：提供与手写 ManualDense 等性能的官方 high-perf value diff API（实测 0.977–1.003× ManualDense，目标 ≥0.95×），解决 boundary diff（TrackValueChanges）性能不及 shadow-diff 的根本矛盾。新 API `CreateDenseValueDiff<TComponent,TValue,TProjector>(QueryDescription?, TProjector)` 返回 `DenseValueDiff`，三阶段 Capture/Drain/Clear 语义等价用户手写 pre/post dense shadow scan。
- **实现**：`DenseValueDiff<TComponent,TValue,TProjector>` 持有 `TValue[]` 按 entity.Id 直索引的 shadow arrays；`Capture(World)` 扫描 query 填充 shadow；`Drain(World, ref TSink)` 再次扫描并调用 `IValueChangeSink<TValue>.OnChanged(entity, old, new)` 回调差异。`Clear()` 重置状态。
- **新接口**：`IValueProjector<TComponent,TValue>`（组件→投影值）、`IValueChangeSink<TValue>`（diff 消费回调）。
- **语义要点**：
  - 默认 query（`null`）自动 `With<TComponent>()`；显式 query 不自动改写。
  - 标准高性能循环是 `Capture -> Drain -> Clear`；连续 `Capture` 会先清上一轮 touched slots，避免离开 query 的旧 ID 污染新 baseline，但会多一个清理 pass。
  - Add after Capture 可能按 default/stale slot 报 value diff；remove/destroy after Capture 不报告。
  - 结构变化仍用 `TrackTransitions`；旧 `TrackValueChanges<T>()` 保留不动。
- **性能路线**：从 boundary diff 转向官方 ManualDense API 化路线。需要便利/透明 API 的用 `TrackValueChanges`；需要最高吞吐的使用 `CreateDenseValueDiff`。二者独立共存。
- **验证（2026-07-08）**：Release 全量测试通过（MiniArch.Tests 825 + HeroPipeline.Tests 5）；DenseValueDiff focused 20/20；soak 16/16 50k frames PASS。HeroComing.Perf 四路对比：Explicit/Dense 0.977–1.003，Explicit/Dict 0.990–1.035。Baseline 门禁 Movement 1983.4 / Attack 1193.4，内存 OK。
- **新增/更新文件**：`src/MiniArch/ChangeTracking/DenseValueDiff.cs`、`src/MiniArch/ChangeTracking/IValueProjector.cs`、`src/MiniArch/ChangeTracking/IValueChangeSink.cs`；`src/MiniArch/Core/World.cs` 新增 `CreateDenseValueDiff` 入口。

## 2026-07-08 TrackValueChanges boundary diff 改造

### 值变更改为 baseline-to-current 扫描

- **价值**：`TrackValueChanges<T>()` 保持 public API 不变，但内部不再在 `World.Set<T>()` / `CommandStream.Set<T>()` 热路径记录 old/new。`.Changes` 读取时扫描当前 world，与 per-entity baseline 对比，返回 net diff。
- **语义升级**：因为追踪的是 baseline 与当前值差异，而不是 Set 调用日志，`GetRef<T>` 直接写和 chunk span 直接写现在也会被捕获。
- **生命周期**：`TrackValueChanges<T>()` 首次创建 tracker 时捕获当前 baseline；`ClearAll()` 推进 baseline；Create/Add 初始值作为 baseline；Remove/Destroy 清对应 baseline。Replay raw Add 成功后也 capture baseline，确保同批 Add→Set 输出 `{ Old=AddValue, New=SetValue }`。
- **新增/更新测试**：`TrackValueChanges_captures_GetRef_direct_write`、`TrackValueChanges_captures_chunk_span_direct_write`、`BUG_Replay_existing_entity_add_then_set_tracks_value_from_add_baseline`。
- **性能目标**：tracking off/on 不改变 `Set<T>` / `CommandStream.Set<T>` 写入路径；读取成本移动到 `.Changes` / `.ClearAll()` 的 O(拥有 T 的实体数) 扫描。Hero 对比数据见 `kb-hero-pipeline-regression.md`。

## 2026-07-08 Net value diff 语义 + swap-remove cancelation（中间方案，已被 boundary diff 取代）

### 值变更语义改为 net value diff

- **价值**：`TrackValueChanges<T>()` 现在报告 net 值变动而非 `Set<T>` 调用日志：
  - A→A：无条目（no-op skip，已在之前的 TEMP 实验中验证，正式化）。
  - A→B→C：只有一条 `{ Old=A, New=C }`（已有行为不变）。
  - A→B→A：条目被 swap-remove 取消（**新增**，等价于无变更）。
- **实现**：在 `RecordValueChange` 的 repeat-Set 路径中，当 latest `New` 等于 first `Old` 时执行 O(1) swap-remove：清当前 entity slot，将最后 dirty 条目移入空位并更新被移 entity 的 slot 指针，`DirtyCount--`。
- **新增测试**：
  - `TrackValueChanges_ignores_noop_set`：A→A 无条目（此前已通过 TEMP skip，正式确认）。
  - `TrackValueChanges_removes_change_when_value_returns_to_original`：A→B→A 条目取消。
  - `TrackValueChanges_revert_via_CommandStream`：CommandStream 路径的 revert 取消。
  - `TrackValueChanges_partial_revert_keeps_other_entities`：一个 entity revert 不影响其他 entity 的条目。
- **验证（2026-07-08）**：全量测试通过（MiniArch.Tests 797 → 801），Hero 门禁通过，GameTickSim 无退化。

## 2026-07-08 Breaking-change 公共 API 重设计 + shared value tracker

### 公共 API 重设计（breaking change）

- **旧 API 全部移除**：`World.Track()`、`ChangeQuery`、`Capture<T>()`、`Previous()`、`ChangeQuery.ValueChanges<T>()`、`ChangeQuery.ClearChanges<T>()`、`World.ClearChanges<T>()`。
- **`TypedChange<T>` 重命名为 `ValueChange<T>`**。
- **新 API 入口**：
  - `World.TrackValueChanges<T>()` → `SharedValueChanges<T>`：值变更。`.Changes`（非破坏性读 span）、`.ClearAll()`（清空 world-shared log）。
  - `World.TrackTransitions(QueryDescription filter)` → `TransitionLog`：结构变更。`.Transitions`（非破坏性读 span）、`.Clear()`（清空本 log）。filter 非空，空则抛 `ArgumentException`。
- **API 简化目标**：取消暧昧的 `Track().Capture<T>().Previous()` 链式调用，替换为两个意图清晰的独立入口。value 不再依赖 query/capture/filter 组合自动化转型。
- **源文件变更**：删除 `ChangeQuery.cs`、`TypedChange.cs`；新增 `SharedValueChanges.cs`、`TransitionLog.cs`、`ValueChange.cs`。
- **内部运行模型不变**：仍使用 world-shared per-type `ChangeTracker<T>`（lazy/null `SharedTrackerRegistry`）、per-TrackTransitions `List<Transition>` + `IChangeQuery.OnTransition` dispatch。性能零回归。
- **测试迁移**：所有旧 API 测试迁移到新 API；新增 `ValueChangeLogTests` 覆盖 `TrackValueChanges<T>` 语义；`TransitionLogTests` 覆盖 `TrackTransitions` 语义。Perf harness 同步（`HeroComing.Perf --track-observer` 改为 `TrackValueChanges<T>()`；`GameTickSim.Perf modified-chunks` 改用 `TrackValueChanges<Position>()`）。
- **验证（2026-07-08，数值由 boss 最终确认）**：Release 全量测试通过（MiniArch.Tests N=?、HeroPipeline.Tests 5）；HeroComing.Perf 门禁通过（Movement ≥1642 / Attack ≥997，内存 OK）；`--track-observer` 稳定；MiniArch.Soak sweep 8/8 PASS。

### Shared value tracker 运行模型（旧条目，保留历史——此处 API 名为旧版 Capture/Previous，非最终 TrackValueChanges/Changes/ClearAll）

- **`Changes` 语义改为非破坏性读**（当时称 `ValueChanges<T>()`）：读取不再自动 drain / clear；用户必须显式清空 dirty log。
- **World-owned per-component shared tracker**：同一个 world + component type 只有一个 `ChangeTracker<T>`；多个 handle 共享同一 log，`Set<T>` 不再随 consumer 数 fanout。
- **no-tracking fast path 恢复为 lazy/null**：`SharedTrackerRegistry` 不再由 `World` 构造时常驻分配；只有需要 old-value observer 创建 tracker 时才 lazy 创建。无 tracker 的场景不注册 transitions、不创建 tracker。该修复将 HeroComing no-observer Movement 从约 1836 恢复到约 1941。
- **热路径收敛**：`SharedTrackerRegistry.GetTracker<T>()` 按 `ComponentType.Value` 直索引；`CommandStream.Set` 只在该组件类型存在 shared tracker 时走 typed tracking，否则保持 no-track fast path。
- **正确性补强**：新增/更新测试覆盖 handle 生命周期顺序、类型隔离、clear 不越权、disposed guard、RestoreState 清 stale tracker、destroy/id reuse 不串脏、shared tracker 复用后按最新 world capacity 补 pre-size。
- **RestoreState observer 连续性修复**：旧 handle 是 live cursor，rollback 后不应要求用户先读一次来 re-arm；因此 RestoreState 改为清空 prediction-era changes 但保留 transition 注册和 shared value tracker，使第一批 post-restore mutation 也被捕获。
- **Perf harness 同步**：`GameTickSim.Perf --modified-chunks` 改为每 tick `ClearAll()`，并新增 1/2/8 同类型 consumer scaling；`HeroComing.Perf --track-observer` 改为不含 old-value 读取（只读 Entity.Id 到 checksum）。
- **验证**：Release 全量测试通过（MiniArch.Tests 818、HeroPipeline.Tests 5）；最终 HeroComing.Perf 门禁 no-observer Movement 1940.1 / Attack 1189.0（阈值 1642 / 997，内存 OK），capture-only observer Movement 1924.5 / Attack 1156.6，transitions=0、changes=0；MiniArch.Soak sweep 8/8 PASS；GameTickSim modified-chunks 跑完。


## 2026-07-06 新增 Change Tracking 知识库（旧版 API：Track/ChangeQuery/Capture/Previous）

- **新增 Change Tracking 子系统知识页**：`kb-change-tracking.md`，覆盖变更追踪核心概念。Get=read/Set=write 契约。tracking-off 零回归（门禁绿）。详见 `kb-change-tracking.md`，设计决策见 `kb-design-rationale.md` §2.11，push-event 误判见 §3.10。
- **`kb-design-rationale.md`** §2 新增 2.11 Change Tracking 子系统决策，§3 新增 3.10 push-event 误判（原 3.10 防御性检查顺移至 3.11），front matter 日期同步更新。
- **`INDEX.md`** 模块地图新增 MiniArch.Core Change Tracking 行，快速入口新增"反应式 / 变更追踪"区。
- **`kb-changelog.md`** 本条目。

## 2026-07-06 ChangeQuery\<T\> fluent filter（旧版 ChangeQuery\<T\>，现被 TransitionLog 取代）

- **ChangeQuery\<T\> 增加 fluent filter（With/Without/WithAny）**（旧版 API，已由 `TrackTransitions(QueryDescription)` + `TransitionLog` 取代）：支持复合签名变更追踪。`QueryCache.Matches` 改 `internal`。Transitions 语义从"组件有无"升级为"签名匹配集进出"。详见 `kb-change-tracking.md`。

## 2026-07-06 long cursor + ClearTransitionLog — 服务器长运行安全

- **ChangeQuery._transitionCursor int→long**：修复 2B 回绕风险（100 ops/s 下约 8 个月溢出）。long 消除该风险，服务器可无限期连续运行。
- **World.ClearTransitionLog() 新增**：List.Clear() 复用内部数组（零 GC），cursor 通过 generation counter + clamp 自动 reset。用户需在每帧所有消费者 drain 完 transitions 后调用，以 bound 内存。
- 不调用 ClearTransitionLog 则 log 单调增长（100 ops/s ≈ 207 MB/天），调用则每帧归零。

## 2026-07-06 架构审阅知识库校准

- **Add/Set/Remove 真实语义校准**：`World.Add<T>` 当前是 ensure+overwrite（已存在时原地覆盖），不是 strict throw；`World.Set<T>` 缺失时抛异常；`World.Remove<T>` 缺失时 no-op。同步更新 `World.StructuralChange.cs` XML doc、`kb-design-rationale.md`、`kb-core-ecs.md`、`kb-architecture-review.md`。历史上 strict Add 曾被文档化，但 B1/B4 证明重复 Add 必须覆盖才能保持 Submit/Replay 收敛。
- **CommandStreamCore mutator 边界校准**：base class 不再公开 public throw mutator，也不再需要子类 `public new` 隐藏；9 个录制 mutator 只存在于 `CommandStream` / `ParallelCommandStream` sealed 子类，base 只提供 `protected *Core` helper 与消费 API。同步更新 `kb-command-stream.md`、`kb-architecture-review.md`。
- **FrameDelta.Validate 状态校准**：`FrameDelta.Validate` 已校验 component data size 与注册表 schema 一致性；`ReplayCore` 的剩余 P2 设计债是无事务回滚/目标 world allocator 兼容性，而非 size 校验缺失。同步更新 `kb-code-review-findings.md`。
- **HeroComing.Perf baseline 提醒**：不手工刷新 baseline；在 `kb-hero-pipeline-regression.md` 标注当前 2026-06-30 阈值可能落后最新 2026-07-05/06 测量，需人工确认后运行 `--update-baseline`。
- **安全猜想记录**：记录 `RestoreState` 不回退 `_archetypeSnapshot` 非 bug；capture 后新 archetype 已发布到当前 snapshot，restore 后空壳 archetype 不影响 query 正确性。

## 2026-07-04 持续审计：4 项代码优化 + 测试覆盖补充

- **World.Clone() 重复 XML doc 修复**：删除第一个冗余 `<summary>` 块（11 行），保留第二个正确的 ID-preserving 描述。
- **GetSegment value-return → ref 替代**：`WorldStateSnapshot.CopyFromChunked` 改用 `GetSegmentRef` 避免 struct 拷贝；删除零调用的 `GetSegment()` 值返回方法。
- **WorldSnapshot.Save 去双缓冲**：`bodyStream.ToArray()` → `GetBuffer()` + span 切片，Save 时减少一次完整 body 拷贝。
- **CommandStream.EmitHierarchyToDelta 零分配**：排序数组改用 `ArrayPool`；比较 lambda 替换为 `HierarchyComparer` 缓存单例。
- **测试补充**：新增 `ChildrenEnumerableTests.cs`（12 个测试覆盖死子实体过滤、重设父实体、零分配验证等边界）。
## 2026-07-04 拆掉 World.Replay + TryResolvePlaceholder 公共 API

- **`World.Replay(FrameDelta)` 删除**：已 `[Obsolete]` 一个版本，函数体只有一行 `ReplayCore(delta)`。CommandStream.Replay() 直接调 `_world.ReplayCore(delta)`。
- **`World.TryResolvePlaceholder()` 改为 `internal`**：`EntitySlot` + `CommandStream.Track()` 完全覆盖用例。CommandStream 内部仍通过 InternalsVisibleTo 使用。
- **`World.ReplayCore()` 改为 `internal`**（原 `private`）。
- **所有调用方迁移**：sample（LockstepSimulator / AuthorityMirrorSimulator / NetcodeVerification）改用 `host.Stream.Replay()` 或 `new CommandStream(world).Replay()`；测试全部迁移到 `new CommandStream(world).Replay()`。
- **删除 4 个 `TryResolvePlaceholder_*` 测试**（测试旧公共 API，EntitySlot 测试已覆盖等价功能）。
- **移除 `MiniArch.Tests.csproj` 的 CS0618 抑制**（不再有 obsoleted API）。
- **`FrameDelta.xml` 引用更新**：全部 `World.Replay` → `CommandStream.Replay`。
- **README Features 行更新**：`World.TryResolvePlaceholder()` → `EntitySlot` + `CommandStream.Track()`。
- **`kb-deferred-create-design.md` TryResolvePlaceholder 节标记为已移除**，指向 EntitySlot。
- 全 Build + 541 Tests + HeroComing.Perf 门禁通过（Movement 2021.5 / Attack 1248.0）。

## 2026-07-03 全量审阅落地（死代码清理 + deadcode.ps1 修复 + 过度防御改善）

### 洁癖全量清扫（YAGNI + static 化 + 命名诚实）

全量系统性扫描 44 个源文件（~8970 行），按"激进 YAGNI、纯函数优先、名字诚实"原则清扫。Build + 500 MiniArch.Tests + 5 HeroPipeline.Tests + HeroComing.Perf 门禁全部通过（Movement 2025.3、Attack 1244.9）。

- **YAGNI：移除 8 处内部/私有方法的无意义 null guard**：
  - `World.ReplayCore(delta)` — private，调用方 `Replay()` 已做 checked
  - `ComponentRegistry.GetOrCreate(type)` — internal class，caller 同程序集
  - `Archetype.CopyColumnsFrom(source, ...)` — internal method
  - `QueryCache.Create(world, ...)` — internal static
  - `WorldClone.Clone(source)` — internal class
  - `Signature(ComponentType[])` / `Signature.CreateNormalized(...)` — internal class
  - `Archetype(signature, ...)` — internal 构造
- **纯函数原则：5 个未用 this 的实例方法改为 `static`**：
  - `World.EnsurePlaceholderMap` — 仅操作参数 ref map
  - `World.GetComponentType<T>` — 仅访问 `Component<T>.ComponentType`（静态）
  - `World.ResolveComponentTypes` — 仅用 `ComponentRegistry.Shared`（静态）
  - `World.MoveEntityCore` — 仅调用参数上的方法
  - `World.CreateQueryComponentSet` — 仅用 `ComponentRegistry.Shared`（静态）
- **名字诚实：3 处重命名**：
  - `GetRequiredLocation` → `RequireLocation` — 该方法 throw（不存在即抛），"Get" 误导
  - `ArrayPoolUtil` → `ArrayPoolStack` — "Util" 模糊，实际实现栈式 PushPooled/GrowPooled
  - `SpanHelper` → `SpanSorting` — "Helper" 模糊，实际提供 SortAndDeduplicate + CombineHashCodes
- **未改动的（经评估后判定合理）**：
  - `ISpanFeeder` 单实现接口 — `Archetype` 和 `HashFeeder` 之间的清洁接缝，不移除
  - `[Conditional("DEBUG")]` 守卫方法 — Release 零开销模式
  - 3 个 bare `catch` in StructuralChange — 回滚补偿逻辑，意图明确
  - 公共 API 的 null guard（`Query.OrderByComponent`、`WorldSnapshot.Save/Load` 等）— 公共边界保留

### 洁癖全量清扫（第二轮 — 顾问检视补漏）

Apply advisor 轮次审阅发现，补充 3 项：
- **YAGNI：删除 `FrameDelta.OpDecoder.BackingBuffer`** — 零引用 dead public property
- **文件与类名同步**：`ArrayPoolUtil.cs` → `ArrayPoolStack.cs`、`SpanHelper.cs` → `SpanSorting.cs`
- **冗余 using/directive 清理**：`World.Create.Generated.cs` 移除无用 `using System.Buffers` + `using System.Runtime.CompilerServices`

全量代码审阅完结，逐项落地。所有 Debug + Release test 绿，HeroComing.Perf 门禁通过（Movement 2002.3、Attack 1217.0）。

- **`deadcode.ps1` 三处 bug 修复**：
  - Bug 1：`$def -split ':', 3` 在 Windows 盘符（`E:`)处断开 → 改为 `'^(.+):(\d+):(.*)$'` regex 解析
  - Bug 2：`rg -c` 输出正斜杠 vs `rg -n` 输出反斜杠 → 比较前统一为 `/`
  - Bug 3：脚本优先使用 `sg -n` 但 ast-grep 不支持该语法 → 移除 sg 分支，固定使用 rg
  - 修完后脚本能正确检测死代码（验证：插入故意死方法后被捕获）
- **旧 `CommandBuffer` 残留死代码删除**：
  - `World.cs: MaterializeReservedEntity(IReadOnlyList<RawComponentValue>, bool)`、`MaterializeReservedEntityCore`、`MaterializeReservedEntityDirect`、`BuildReplaySignature` — 整条 IReadOnlyList 链只有 3 个空组件调用方，替换为 `MaterializeEmptyReservedEntity`（2 行 inline helper）
  - `FrameDelta.cs: AddAdd/AddSet(byte[] 重载)`、`AddComponentData`、`WriteDataWithSize` — 热路径用 unsafe 变体，byte[] 重载零调用
  - `FrameDelta.cs: ReadData()` — 零调用（ReplayCore 用 ReadVarint+ReadBytes）
- **组件相关死代码删除**：
  - `ComponentType.cs` 的 `implicit operator int` 和 `explicit operator ComponentType(int)` — 零调用（全库用 `.Value`）
  - `ComponentRegistry.cs: GetRegistryHash()` + `_cachedRegistryHash` 字段 + `ComputeHash` — 零调用，无人读取该 hash
- **公共 API 简化**：
  - `World.TryGetEntityVersion()` — 零调用，`IsAlive` 已覆盖，按 YAGNI 删除
- **过度防御改善**：
  - `CommandStream.Clear(releaseReserved)` 的 if/else 双分支合并为单循环+条件
  - `Archetype.RebuildFlatEntities()` 移除冗余 `_cachedFlatEntitiesGeneration = -1`（`_flatEntitiesGeneration++` 已使缓存失效）
- **kb 同步**：`kb-changelog.md` 本条目

外部 review 确认的问题逐项落地，全部 Debug+Release test 绿，HeroComing.Perf 门禁通过（Movement 1941.8、Attack 1208.9）。

- **死代码删除**：`Core/InlineMap.cs` + `Core/OverflowPool.cs`（约 200 行）。二者构成互相引用的孤立簇，零实例化、零外部 caller、零测试。`deadcode.ps1` 因按符号名统计文本出现次数（自引用计数 >0）而漏报——已知检测盲区。纯删除，IL 仅减少。
- **API 重命名 `GetFirst<T>()` → `GetSingleton<T>()`**：旧 `GetFirst<T>` 用 `CreateArchetypeCache<T>` 缓存只命中**单组件 `{T}` 原型**，多组件原型里的实体被静默漏掉（语义与 XML doc "stores component T" 不符，且无测试覆盖该边界）。新 `GetSingleton<T>` 全量扫描 archetype，返回**唯一**含 T 的实体（singleton 语义：0 或 >1 抛异常），O(archetypes) 冷路径。同时删除随之变死的 `TryGetCreateArchetype<T>`。
- **测试**：`WorldLifecycleTests.cs` 删除 3 个 GetFirst 用例，新增 5 个 GetSingleton 用例，其中 `GetSingleton_finds_entity_in_multi_component_archetype` 作为回归用例固化旧 API 的缺陷已修复。
- **P4 防御性契约**：`CommandStream.CloneImpl` deferred 路径原来忽略 `TryGetPendingBatch` 返回值（依赖 `CreateDeferredImpl` 必设 `_lastCreated` 的隐式契约），改为显式检查并 fail-fast throw。运行时行为零变化，纯防回归。
- **文档校准（3 处陈旧/矛盾）**：`kb-architecture-review.md` StructuralChange "upsert/Add-Set alias" 改为 strict（指向 §2.9）；`kb-core-ecs.md` 坑点 "Set 静默添加" 改为 strict；`kb-core-ecs.md` 重复的 WorldStats 行去重。
- **设计原则一致性**：删除死代码兑现"激进 YAGNI"；GetFirst→GetSingleton 兑现"名字诚实"（singleton 实为 singleton）；显式契约兑现 fail-fast 风格。

## 2026-07-01 ComponentSchema 握手 API

新增 `ComponentSchema.Fingerprint()`——跨进程交换 FrameDelta 前的注册表兼容性校验，填补 FrameDelta wire 格式用裸整数 id 编码组件类型但无检测机制的缺口。

- **新增 `src/MiniArch/ComponentSchema.cs`**（public static 门面）：`Fingerprint()` 返回 32 字节 SHA-256 指纹（哈希内容 = `count + 每个类型 FullName（按 id 顺序）`，顺序敏感）。同一份二进制 lockstep 下注册顺序天然确定，指纹校验连接基线；运行时分叉由 per-frame `world.Checksum()` 检测。
- **`ComponentRegistry.cs` 新增 `GetFingerprint()`**（internal）：用 `IncrementalHash` 流式追加。
- **`FrameDelta.cs` 注释更新**：原"add a type-mapping header at the transport layer"改为指向 `ComponentSchema.Fingerprint`。
- **设计原则**：YAGNI（不做映射表协商、不做注册锁定）；纯函数（静态、无副作用）；概念唯一（一个指纹、一个表示）。
- **新增测试** `ComponentSchemaTests.cs`（7 个）：顺序一致/不一致、类型集不同、数量不同、返回长度、空注册表、逐步注册时指纹实时变化。
- **kb 同步**：`kb-lockstep-playbook.md`（新增步骤 0）、`kb-core-ecs.md`（架构段 + 用户 API 表）。

## 2026-07-01 代码硬化（7 个低垂果实）

完整的代码硬化执行计划见 `docs/internal/plans/2026-07-01-miniarch-codebase-hardening-plan.md`。
所有 7 个 Task 已完成，Debug + Release dotnet test 全绿。

- **Task 1 — 整数 isqrt**：`HomingBulletSteerSystem` 的 `Math.Sqrt` 替换为纯整数 `IntMath.Isqrt`，demo 的 1000 帧 checksum 现在真正跨硬件确定。新增 `IntMathTests.cs`（13 边界用例）。
- **Task 2 — FrameDelta wire 预算**：`MaxFrameBytes`（16 MiB）和 `MaxOpsPerFrame`（1M）在 Deserialize 入口和 OpDecoder 循环中 fail-fast，关闭 wire OOM 攻击面。新增 2 个 `[Fact]`。
- **Task 3 — `#if DEBUG` → `[Conditional("DEBUG")]`**：8 个 `#if DEBUG` 全部转换为 `[Conditional]` 方法（`ValidateAlive`、`AssertValidRow`、`AssertPositiveElementSize` 等）。Zero `#if DEBUG` 残留。
- **Task 4 — `Entity.IsPlaceholder`**：新增 `IsPlaceholder`（Id==-1, Version>=0）和 `IsUnmappedSentinel`（Id==-1, Version<0）属性。9 处 placeholder 检测站替换为 `entity.IsPlaceholder`。
- **Task 5 — WorldSnapshot CRC32**：格式版本 3→4，Save 附加 `Crc32.HashToUInt32` 尾部校验；Load 对 v4 验证 CRC、v3 向后兼容。新增 `System.IO.Hashing` 依赖 + 3 个 `[Fact]`。
- **Task 6 — FsCheck PBT**：集成 FsCheck 3.0，`Snapshot_roundtrip_preserves_canonical_checksum` 属性（MaxTest=200）通过。generator 覆盖 Position/Velocity/Health 组合。
- **Task 7 — SpanFeeder struct 接口**：`delegate void SpanFeeder` 替换为 `ISpanFeeder` struct 接口 + `HashFeeder` 特化结构，checksum 路径闭包分配消除。`FeedColumnData`/`FeedRowData` 改为泛型 `ref TFeeder`。


外部 review 出的三项高优改动全部落地（A1 + E1/E2 + B3）：

- **A1：`MiniArch.Core.Query` → `MiniArch.Core.QueryCache`**（internal 重命名，免门禁）。消除 public struct `MiniArch.Query` 与 internal class `Core.Query` 的命名空间碰撞。涉及当时的 `Core/Query.cs` 类定义（当前为 `Core/QueryCache.cs`）、`Core/QueryIterators.cs`、`Query.cs` facade、`World.QueryCache.cs`、`World.cs` 字段类型、19 个 test/benchmark 文件的 `using MiniQuery = ...` 别名。
- **E1+E2：`WorldStateSnapshot` 生命周期 + rollback 池**。原 `_stateSnapshotSpare` 单 slot 改为 `Stack<WorldStateSnapshot>` 池；新增 `IsRecycled` 公共属性；`RestoreState` 对已 recycled 的 snapshot 抛 `InvalidOperationException`（修复原静默状态污染 bug）；支持 GGPO 多帧深度回滚窗口稳态零 GC。新增 4 个测试覆盖：recycled 标志、double-restore throw、多帧乱序 restore、稳态池复用。
- **B3：`IChunkForEach` 接口**（`src/MiniArch/Query.cs`，当前接口声明在 `IChunkForEach` 段）。新增 `Query.ForEachChunk<TForEach>(ref TForEach)` 和 `ForEachChunkParallel<TForEach>(TForEach)`，零分配 + JIT 特化去虚化。保留原 delegate API。同步重构：抽出 `BuildEntityRangePartitions` helper 让 delegate/IChunkForEach 两套并行入口共用 partitioning。
- **`EntityInfo` 从公共 API 删除**：`RowIndex` 对用户无用（`Archetype` 是 internal 字段且无意义），改 `internal`。`World.TryGetEntityVersion(Entity, out int)` 作为公共替代。`TryGetLocation` 改 `internal`。涉及 `EntityInfo.cs`、`World.EntityLifecycle.cs`、`docs/README.md`、`kb-core-ecs.md`。
- **CHANGELOG**：新增 2.2.0 条目。
- **kb 同步**：`kb-architecture-review.md`（§4b 新增"回滚快照池"、§6 Query 系统更新、P3b 新增"已修复"段）、`kb-core-ecs.md`（用户 API 分层表加 IChunkForEach 行、命名说明改为 QueryCache）、`kb-snapshot-persistence.md`（WorldStateSnapshot 生命周期段全新）、`kb-parallel-query.md`（API 段加 IChunkForEach、决策段重写、不做的事表更新）。

## 2026-06-30 第二轮 agent 反馈修复

基于 6 个 agent 再次审计的反馈，做了以下增量修复：

- **阈值对齐（历史记录）**：当时 Movement 阈值 1209→1210（1512.5 × 80% = 1210.0，此前 1209 是舍入误差）。当前门禁阈值以后续 `kb-hero-pipeline-regression.md` 为准。
- **`kb-hero-pipeline-regression.md` 加"如果失败"段**：门禁失败时直接给出 profiling 命令和热点路径索引。
- **`kb-profiling-workflow.md` 脆路径修复**：硬编码 DLL 路径改为 `dotnet run --project`；加交叉链接到 `kb-cache-optimization.md` 热路径分析表和 `kb-query-invalidation.md`。
- **`kb-architecture-review.md` O1-O5 加链接**：每条可优化点现在指向对应的 kb 页。
- **`kb-repo-overview.md` 加 Quickstart**：构建/测试/门禁命令的速查。
- **`INDEX.md` 加 `_template.md` 引用**：新增知识页时提示先看模板。
- **`kb-core-ecs.md` Destroy+Create 坑点改善**：加结论（当前线程安全/理论风险）、加 repro 方向、加测试文件引用（缺用例`Destroy_then_Create_same_frame_recycles_id_with_incremented_version`）。
- **`kb-glossary.md` 加 Tag 条目**：明确 MiniArch 中标签就是零大小组件，`With<T>()` 即可查询。
- **`kb-chunk-storage.md` Storage Invariants 加测试映射列**：每个不变量关联可能失败的测试文件。

## 2026-06-30 知识库结构优化

基于 6 个不同角色 agent（新人/Bug fix/Perf/Feature/Lockstep/Refactor）的视角审计，做了以下结构调整：

- **`kb-cache-optimization` 全文重写**：删除已废弃的 CommandBuffer/TryGetArchetype 优化段（P7/P9/P10/P12/P13/P14/P15），保留当前有效内容，重组为主题分组而非 P 编号。
- **changelog 从 INDEX.md 拆出到本页**：INDEX 只保留模块地图和快速入口，减少导航噪音。
- **新建 `kb-perf-harnesses.md`**：4 套 perf harness 的消歧矩阵（PipelineBenchmarkTests / HeroComing.Perf / SubmitAndSnapshotAsync / GameTickSim）。
- **新建 `kb-lockstep-playbook.md`**：端到端帧同步 spine 页，整合 5 个碎片化页面的导航。
- **新建 `kb-glossary.md`**：术语表（GGPO/SoA/LEB128/Tier 等）。
- **去冗余**：World partial 文件列表权威源只在 `kb-architecture-review.md`，其他页改为链接；FrameDelta Merge 历史后来合并回 CommandStream 页。
- **跨链接修复**：CommandStream / Deferred Create 互链；perf 页面互联。
- **合并墓碑页**：DebugMetrics 历史合并到 `kb-architecture-review.md` 已删除子系统段。
- **`kb-core-ecs.md` 补坑点**：同帧 `World.Destroy + World.Create` 的 id 回收/version 一致性。
- **`kb-chunk-storage.md` 加 Storage Invariants 集中段**。

## 2026-06-30 全库知识库校准

本次全库审阅修正了 kb 文档落后于代码演进的漂移，全部为 .knowledge/ 文档改动，零 IL 差异：

- **路径漂移（10 个 kb 页）**：`shared/MiniArch.SharedInfrastructure/` → `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/`；`scripts/` → `tools/scripts/`；`perf/` → `tools/perf/`；`docs/plans/` → `docs/internal/plans/`；`benchmarks\` → `tests\`。涉及 kb-repo-overview / kb-profiling-workflow / kb-throughput-workflow / kb-gameticksim-scenarios / kb-commandstream-game-perf / kb-test-workflow / kb-cache-optimization / kb-ecs-comparison。
- **`kb-query-invalidation` 重大重写**：原正文声称 `AppendNewArchetypes` 是"全量重建"，与代码不符（`Query.cs:190` 是 append-only 增量扫描，从 `_lastArchetypeCount` 起）。front matter 描述原本正确但正文整段错了。改为正确的两段式增量失效描述。
- **`kb-user-api-layering` 重大重写**：原描述 `MiniArch.Core.Query.Create(...)` 公开 advanced 入口、`MiniArch.Query.Advanced` 暴露 Core.Query、`EachSpan` API 等均与现状不符（Core.Query 是 internal；Advanced 是 internal；EachSpan 已删除）。改为基于现状的 facade 描述。
- **`kb-test-workflow` 测试文件名**：`CommandBufferTests.cs` → `CommandStreamTests.cs`；补充缺失的 `WorldStatsTests.cs`、`ParallelQueryTests.cs`、`FrameDeltaDeterminismTests.cs`、`CommandBufferGamePerfTests.cs`。
- **`kb-cache-optimization`**：删除已不存在的内部 `Chunk` struct 引用（实际只有 public `ChunkView`）。
- **`kb-ecs-comparison`**：失效机制行从"全量重建"改为"两段式增量"，并加交叉引用指向 `kb-query-invalidation`。
- **`kb-command-stream`**：`EnsureReplayReservation` 行号 418 → 451。
- **残留漂移修复**：`kb-architecture-review` partial 计数 6→7 + 行号修正；`kb-command-stream` ReplayCore 行号 450→481 + 测试名修正；`kb-core-ecs` 补 World.SnapshotBridge/Checksum + Archetype.TestHooks 到 partial 列表。

> 教训：`kb-architecture-review.md` 末尾警告的"曾经存在的 kb 文档落后于代码演进"在本次审阅中被实证——多页错误描述持续了 1–3 个月。后续架构变更必须同步更新对应 kb 页（AGENTS.md §4 已强制）。
> 同日曾拆分 Checksum 与 FrameDelta Merge 专题页，后来分别合并回 Snapshot Persistence 与 CommandStream，避免重复事实源。

## 2026-06-30 文档单一事实来源收敛

- **性能阈值对齐（历史记录）**：AGENTS.md 与 CONTRIBUTING.md 的回归阈值统一指向当时 `kb-hero-pipeline-regression.md` 的 80% baseline（Movement ≥1210 / Attack ≥767 rounds/s，后修正为精确值 1210）。当前门禁阈值以后续 `kb-hero-pipeline-regression.md` 和 `AGENTS.md` 为准；此前 AGENTS.md 写 1407/854、CONTRIBUTING.md 写 866/200 均已过期。
- **回滚路径文档纠偏**：README/AGENTS 历史把 `World.Clone()` 推荐为回滚方案，但 2026-06-29 起真正的高频回滚路径是 `CaptureState/RestoreState`。现 README Frame-Sync 示例、Features、When-to-Use 表、`docs/comparison.md`、`docs/README.md`、`World.Clone()` XML doc 均已区分二者职责。`World.Clone()` 现定位为"分支/独立副本"。
- **`kb-snapshot-persistence` 补 WorldStateSnapshot 段**：澄清三套状态复制机制（WorldSnapshot / WorldClone / WorldStateSnapshot）职责正交。

## 2026-06-29 DeferredEntities flag

- **`CommandStream.DeferredEntities` flag**：`false`（默认）时 `Create()`/`Clone()` 分配 real id（单机）；`true` 时返回 placeholder（多 host lockstep）。`Snapshot()` 按 flag 输出 placeholder delta 或 real-id delta。`SubmitAndSnapshotAsync()` 始终输出 real-id delta。
- **删除 `CreateImmediate()` / `CloneImmediate()`**：公共 API 和 `ICommandRecorder` 接口同步移除。`DeferredEntities=false` 时 `Create()`/`Clone()` 即原 immediate 行为。
- **`Snapshot()` 不再泄漏 host world id**：`DeferredEntities=true` 时跳过 `ResolveDeferredCreates()`，delta 保留 placeholder。
- **ReplayCore placeholder→local 映射**：`_replayPlaceholderMap` 按 seq 索引，每帧 `mapLen=0` 重置防 stale。`ResolveReplayEntity` 加 bounds check。
- **`_replayPlaceholderMapLen` 字段删除**：mapLen 现在是 ReplayCore 局部变量，不复用跨帧。
- **WorldSnapshot free list 持久化**：格式 v3 直接序列化 free list 数组到流末尾，不再调用 RebuildFreeIdStack。`WorldClone` 改为 `CopyFreeIdsFrom`。新增 `Save_load_preserves_free_id_allocation_order` 验证测试。
- **`WorldStateSnapshot.cs` 接入 World**：`World.CaptureState()` / `World.RestoreState()` 在稳态零分配地备份/恢复 Records、FreeIds、per-archetype 数据（非 chunked + chunked）、Hierarchy。`_createArchetypeCacheGeneration++` 使 query cache 失效。4 个端到端测试验证：state preservation、deterministic ids、idempotency、cache invalidation。
- **XML docs 明确区分 `WorldSnapshot` vs `WorldStateSnapshot`**：`WorldSnapshot` 的 doc 写明"NOT for in-memory rollback"，`WorldStateSnapshot` 的 doc 写明"NOT for persistence/network"。`WorldStateSnapshot` 改用 `int[] FreeIds + int[] FreeIdVersions` 避免依赖 `World.RecycledEntity`（private 嵌套类型）。
- **Tier 1 完整实现**：`World.CaptureState()` / `World.RestoreState()` 通过 Array.Copy 在稳态零分配地备份/恢复 Records、FreeIds、per-archetype 数据（非 chunked + chunked）、Hierarchy。`_createArchetypeCacheGeneration++` 使 query cache 失效。预测帧创建的空 archetype count 被置零。4 个端到端测试验证：state preservation、deterministic ids、idempotency、cache invalidation。
- **死代码清理 + Delta 确定性排序**：删除 `RebuildFreeIdStack()`（v3 格式后零调用点），kb-snapshot-persistence 移除其引用。`EmitHierarchyToDelta` 按 `child.Id` 排序输出，消除 Dictionary 迭代顺序导致的 delta 字节级非确定性（不影响 entity ID）。

## 2026-06-29 Checksum 加固

- **Archetype 存储零填充**：`CreateStorage` 从 `GC.AllocateUninitializedArray` 改为 `GC.AllocateArray`（零初始化），消除组件 struct padding 字节中的未定义值导致跨 peer checksum 不一致的风险。
- **CanonicalChecksum 加入 free list**：`ComputeCanonicalChecksum` 在实体/组件/层级之后追加 free list 中每个 (Id, Version) 对。此前 canonical checksum 仅覆盖活实体，若两 host 因 bug 出现不同 free list 但活实体一致时无法检测。
- **暴露 FreeList 内部 API**：`World.RecycledEntity` 从 `private` 改为 `internal`，新增 `World.FreeList` 属性供 checksum 访问。

## 2026-06-28 CommandStream API 统一

- **CommandStream 并行 API 统一**：删除 `SetConcurrent`/`AddConcurrent`/`RemoveConcurrent` 专用方法，`ParallelRecording=true` 时所有 Record API 透明切换为并发实现。单线程零退化。

## 2026-06-22 全库审阅

- **修复 CommandStream.BuildFromFrozen bug**：`EmitHierarchyToDelta` 被重复调用两次，导致 FrameDelta 中 AddChild/RemoveChild 操作重复写入
- **知识库全面更新**：修正过时文件路径（Ecs/Query.cs → Query.cs）、删除不存在的文件引用（SpanQueryIterators.cs、ChunkViewTyped.cs）、修复旧字段名引用（_archetypeVersion → _createArchetypeCacheGeneration）

## 2026-06-08 大重构

- **World 拆分为 partial 文件**：World.cs + World.EntityLifecycle.cs + World.Create.Generated.cs + World.QueryCache.cs + World.StructuralChange.cs
- **Archetype 拆分为 partial 文件**：Archetype.cs（字段/metadata）+ Archetype.Storage.cs（存储操作）
- **Edge cache 使用直索引 `Archetype?[]`**（按 componentId 直索引，O(1) 查找）
- **DebugMetrics 整个子系统已删除**（历史结论已合并回架构页）
- **FrameDelta 热路径 struct 大幅缩小**（Movement +50% / Attack +29%）
- **ComponentMask 扩展为 512-bit**（8 × `ulong`），覆盖 component id 0..511 的快速匹配
- **新增分段存储模式**：Archetype 超过阈值后自动切换为多 Segment 模式（详见 `kb-chunk-storage.md`）

## 2026-07-06 transition log 重构（旧版 ChangeQuery，最终 API 为 TrackTransitions + TransitionLog）

- **transition log 从 World 共享重构为 per-ChangeQuery 私有**（旧版 API，已由 `TrackTransitions(QueryDescription)` + `TransitionLog` 取代）：每个 `ChangeQuery<T>` 持有自己的 `List<Transition>`。World 在结构操作时通过 `IChangeQuery.OnTransition` 将变更 dispatch 到所有注册的 query（`List<WeakReference<IChangeQuery>>`），每个 query 独立 filter 后存入自己的 log。
- **Entered/Exited 在 dispatch 时确定**（不在消费时）：预过滤，log 只存匹配的 `Transition`（12B/条），不存全量 `TransitionEntry`。
- **Transitions() auto-clear**（旧版 API，现为 `.Transitions` 属性非破坏性读 + 显式 `.Clear()`）：drain 时 `ToArray()` + `List.Clear()` 复用内部数组，零 GC。无需 `ClearTransitionLog()`。
- **TransitionEntry 删除**：旧 `(Entity, OldArchetype?, NewArchetype?)` 不再需要——Entered/Exited 在 dispatch 时已确定，不再存储 old/new archetype。
- **ClearTransitionLog() 删除**：每个 log 自管 buffer，drain 即 clear，无需 world 级协调。
- **服务器长运行安全 by design**：log 以 "drain 后清零" 为界，不再 "全 World 共享单调增长"。

## 2026-07-12 Hardening Roadmap M1-M9 批量执行

遵循 `kb-hardening-roadmap.md` 的优先级顺序，批量落地以下加固条目：

### M1 — Int 溢出防线（P0，全部落地）
- **M1.1**：`ComputeColumnLayout` 加 `checked{}` 保护，溢出时抛 `OverflowException`
- **M1.2**：`ComputeSegmentEntityCapacity` 重写：除零防护（perEntity=0 → 65536）、20-bit MaxSegCap 钳位、`RoundUpToPowerOf2` 在 (int) 转换前钳位防止截断为负
- **M1.3**：Archetype 构造函数初始容量已在 M1.2 的上限钳位中覆盖
- **M1.4**：5 处 `N * elemSize` 改为 `checked((uint)(N * elemSize))`（ConvertToChunked、EnsureCapacity flat 拷贝、RestoreFlatBackup 两路径、WorldStateSnapshot restore）
- **M1.4.5**：`WriteColumnOrderedTo` 的 `new byte[count * size]` 和 `GetColumnBytes` 的 `count * elemSize` 用 `checked` 保护
- **M1.5**：`ReserveBatchBufSpace` 加 `_batchBufLen > int.MaxValue - size` 溢出检测 + `ThrowBufferOverflow()`；`Array.Resize` 的 `* 2` 用 `Math.Min(..., 0x7FFFFFC7)` 钳位
- **M1.6**：`GrowPendingBatchFor` 的 `while (newLen <= entityId) newLen *= 2` 加溢出兜底（`maxPendingBatch = 0x40000000`）
- **M1.8**：`EnsureEntityCapacity` 和 `PushFreeIdUnsafe`/`EnsureFreeIdCapacity` 的倍增溢出用 `Math.Min(*2, maxArray)` 保护
- **M1.9**：`ReadVarint` 解码循环后加 `if (result < 0) throw`，捕获 LEB128 编码值 > int.MaxValue 的符号溢出。5 个攻击面测试相应更新

### M2 — 退化性能保护（注释落地）
- `DestroyCollectedEntities` 添加 O(N×groupCount) 性能注释，附评估结论
- `GetSingleton<T>` 添加 O(archetype_count) 冷路径注释

### M3 — 栈安全（P1）
- **M3.1**：`World.ReplayCreateOpCore` 的 `stackalloc byte[scratchSize]` 在 scratchSize > 256 时改用 `ArrayPool<byte>.Shared.Rent`
- **M3.2**：`MaterializeCreateManyGroup` 的两个 `stackalloc ComponentType[componentCount]` 改为 `componentCount <= 64 ? stackalloc : ArrayPool.Rent`

### M6 — 并发安全契约（Debug 断言 + 契约，不入侵 Release 热路径）
- World 新增 `_structureChangeInProgress` 计数器 + `BeginStructChange/EndStructChange/AssertNoStructChange`（`[Conditional("DEBUG")]`）
- 结构化变更入口（`CreateInArchetype`、`Destroy`、`Add<T>`、`Remove<T>`）包裹 Begin/End
- Query 入口（`QueryCache.GetChunkViewSpan`）加 `AssertNoStructChange`

### M8 — 恶意输入安全（P0）
- **M8.2**：Replay 路径 `ReplayCreateOpCore` 加 `Debug.Assert` 检测 delta 声明的 dataSize 与 archetype.elementSize 一致
- **M8.3**：`PreScanForCapacity` 的 `maxEntityId` 增长用 `Math.Min(id, Math.Max(_records.Length * 2, 65536))` 钳位
- **M8.4**：`WorldSnapshot.Load` 的 `entitySlotCount` 加 `maxReasonableSlots = 256M` 上限检测
- **M8.5**：`HierarchyTable.AddChildRestored` 加 Debug-only 循环层级检测（`IsAncestorOf` 上溯检查）

### M9 — API 输入验证
- **M9.1**：`ChunkView.GetSpan<T>` 加 `Debug.Assert` 检测组件存在性 + `AssertInitialized`
- **M9.2**：`EntityAccessor.Get<T>/Set<T>` 加 `Debug.Assert` 检测组件 + 非 default 初始化
- **M9.3**：`ChunkView` 加 `AssertInitialized` 方法
- **M9.4**：`CommandStreamCore.Replay(FrameDelta)` 加 `ArgumentNullException.ThrowIfNull(delta)`
- **M9.5**：`SubmitAndSnapshotIntoAsync` 加 `ArgumentNullException.ThrowIfNull(target)`
- **M9.6**：`WorldSnapshot.Load` 加 `snapshotBytes.Length < 8` 截断流友好异常
- **M9.7-M9.10**：XML doc 补充（`Remove<T>` 静默 no-op、`CommandStream.Add/Set/Remove` 静默丢弃、`EntityCount` 可能为负、Entity 无 World 关联）

### M4 — 契约显式化
- `Archetype.Storage` 新增 `AssertSegIdx` 方法 + `GetColumnRef` 静态方法加 segment 越界 Debug.Assert

### M7 — 资源生命周期
- **M7.1**：删除 `Archetype._owner` 死代码字段及 World.cs 中的赋值

### 验证
- `dotnet test -c Release`：MiniArch.Tests 964/964 PASS，HeroPipeline.Tests 5/5 PASS
- `HeroComing.Perf --check-baseline`：Movement 1692.4 ≥ 1642，Attack 1103.3 ≥ 997，Memory OK
- `MiniArch.Soak --sweep 8 --frames 10000`：8/8 PASS
- 无性能退化（所有热路径改动仅在 DEBUG 下生效或为冷路径）


