# 空间变化历史实施计划

**目标** 在空间分析中按时间定位增长，在索引状态显示缓存估算用量和预算。

**实现** 只在实时卷发布时统计已观察到的变化，按时间汇总并限制缓存内存。所有卷共用写入周期，后台批量追加到独立的按日压缩文件。桌面异步合并磁盘和内存中的历史。

- [x] 在 `tests/NtfsSearch.Tests/SpaceHistoryTests.cs` 先用受控索引和时钟验证增减、移动、缓存压力、跨天、失败恢复和退出。
- [x] 在 `NtfsSearch.Core` 内分开实现变更计算、有界缓存、按天追加压缩块和按卷查询。复用实时索引可见行和完整文件身份，排除自身存档。
- [x] 在 `DesktopSettings`、`DesktopSession`、`SearchHost` 和 `MemoryVolumeBackend` 连接设置、状态、采样、实时发布、异步查询和正常退出。
- [x] 在 `SpaceAnalysis.vue` 中复用磁盘选择，接入 `SpaceHistory.vue` 与曲线。设置保留跨标签草稿，索引状态面板展开时刷新估算值，补齐两种语言的译文。
- [x] 更新手册及版本，通过 `scripts/build-windows.ps1` 构建便携版。用 `tests/desktop-smoke.py` 和独立桌面上的 `tests/desktop-window.mjs` 分别验证 `--space-history`。
- [x] 记录缓存估算、并发查询和压缩结果，详见[空间变化历史测量](../../benchmarks/space-growth-0.26.0/README.md)。
