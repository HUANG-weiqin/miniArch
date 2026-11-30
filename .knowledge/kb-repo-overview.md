---
title: Repository Overview
module: Workspace
description: How to navigate the repo and where to start
updated: 2026-11-30
---
# Repository Overview

## 这个模块是干什么的

- 给后续 agent 提供仓库导航入口
- 说明先读哪些文件，再读哪些文件
- 约定常用构建、测试和验证命令

## 架构

- 核心组成：
  - `AGENTS.md`：仓库级协作约束
  - `.knowledge/INDEX.md`：知识库目录
  - `src/MiniArch/`：ECS 运行时源码（Core/ + Query.cs 等顶层文件）
  - `tests/`：单元测试（`MiniArch.Tests`，只引用 `src/MiniArch`）、Hero pipeline（`HeroPipeline.Tests`）、BenchmarkDotNet 与 runner 宿主（`MiniArch.Benchmarks`）、共享 runner/场景（`SharedInfrastructure/`）
  - `tools/perf/`：独立 perf / ValueLab 项目（HeroComing.Perf 等，清单见 `kb-perf-harnesses.md`）；`tools/soak/`、`tools/lockstep-soak/`：浸泡测试
  - `miniArch.sln`：**每个被跟踪的 csproj 都在里面**（2026-11-30 起 21 个，含 tools、soak 与 samples）；`tools/scripts/build.ps1` 在构建前比对 `git ls-files *.csproj` 与 `dotnet sln list`，缺项即失败
  - `tools/scripts/`：可直接执行的 build/test/verify/profiling 包装脚本
- 数据流 / 控制流：
  - 新 agent 先读 `AGENTS.md` → `.knowledge/INDEX.md` → 最贴近任务的 `kb-*.md`
  - 验证改动通过 `tools/scripts/verify.ps1`

## 决策

- 协作入口放在根目录，便于 agent 先找到入口再进入实现细节
- 用脚本包一层 `dotnet` 命令，减少每次记忆项目路径的成本
- 共享基础设施（ThroughputRunner、BenchmarkWorldFactory、QueryProfilingRunner、GameTick 场景等）放在 `tests/SharedInfrastructure/MiniArch.SharedInfrastructure/`，现在只服务 `MiniArch.Benchmarks` 与 `GameTickSim.Perf`（MiniArch.Tests 不再引用它）
- 知识页按单主题文件拆分，避免一个文档混合导航、架构和测试信息

## 快速开始（构建 / 测试）

```bash
# 全量构建（必须 -c Release 用于性能测量；sln 覆盖全部 21 个项目）
dotnet build miniArch.sln -c Release
# 或带 sln 成员检查的脚本（默认 Debug）
.\tools\scripts\build.ps1 -Configuration Release

# 运行全部测试
dotnet test miniArch.sln -c Release

# 运行特定测试（按测试名过滤）
dotnet test miniArch.sln -c Release --filter "Chunked_mode_*"

# 回归门禁（架构变更后必跑）
dotnet run -c Release --project tools/perf/HeroComing.Perf --check-baseline

# 从已提交的版本生成本地 NuGet 包（默认输出 artifacts/nuget）
dotnet pack src/MiniArch/MiniArch.csproj -c Release

# 生成知识库新页面前先看模板
# .knowledge/_template.md
```

## 认知模型

- 仓库的"地图"和"操作台"

## 入口

- 第一次读：`README.md` → `.knowledge/INDEX.md` → `.knowledge/_template.md`
- 协作验证入口：`tools/scripts/verify.ps1`

## 坑点

- 知识页改名后必须同步更新 `INDEX.md`
- 脚本命令变化后必须同步更新 README
- 包版本以 `src/MiniArch/MiniArch.csproj` 的 `VersionPrefix` 为单一来源，发布时同步 `CHANGELOG.md`；删除公共 API 属于 major 升级。
- 本地包目录 `artifacts/nuget` 可直接注册为 folder feed。只打包不等于已验证消费：用独立 `PackageReference` 工程还原并运行 smoke，避免复用同版本旧缓存；包对应的 `v<version>` tag 必须指向已提交且经过验证的发布提交。本地发布不隐含远端 push。
- 显式授权 push 时，先确认目标分支可 fast-forward，再原子推送该分支与本次版本 tag；不使用 force 或 `--tags` 传播其他本地标签。核对远端 refs 与发布提交一致；Git push 不等于向 nuget.org 发布包。
- 新增共享基础设施后，必须同步更新对应的知识页路径
- 新增任何 csproj 都要 `dotnet sln miniArch.sln add`，否则 `build.ps1` 失败；不要用 `.gitignore` 规则盖住被跟踪的文件（2026-11-30 起 `git ls-files -ci --exclude-standard` 为空）
- World 和 Archetype 现在是 partial 类，修改时注意 partial 文件的编译范围
