# Vesper 接续摘要

更新：2026-12-06。默认只补读本摘要；模块规格按需查阅，今后演进路线与待做计划见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已发布 `v0.1.1-beta.1` 于 `main`（含 Phase 3.5、4A/4A+、4B/4C DirectML AI 伴奏分离、三档导唱、`MainWindow.WindowChrome.cs` Win10 顶边/全屏白条修复、`DecodedAudioDeck` 300ms 缓冲＋60ms 预填充起播修复，以及双架构便携包 `scripts/package-github.ps1` 修复）。
- **Phase 4B/4C 与第一、二批安全健壮性加固已于 2026-12-06 经 Casper 实机人工验收通过并推送至 `origin/main`**：
  - **缓存、分离内存与曲库备份**：`SeparatedCacheStore` / `MainWindow.Separation.cs` 仅管理自有 `{hex}_{model}.flac`、校单层路径、坏索引备份 `.bak` 并暂停孤儿清理、禁与曲库重叠并警告已有非缓存 FLAC；`FfmpegFlacCodec` 设 20 分钟分离上限、预分配双声道缓冲并在分离/编码后及时释放 PCM；`LibraryStore` 写前 `Flush(true)` 保留 `library.json.bak` 并支持缺失/损坏自动恢复。
  - **下载安全、媒体白名单与运行保护**：`SeparationModelDownloader` / `ArtworkDiskCache` 禁用自动重定向并校验每跳与最终主机（含 `hf.co` / `archive.org` CDN）、模型严格按 `ExpectedBytes` 截断与校验 `Content-Range`/跨镜 `.part`、会话指纹绑定长度与修改时间、封面校验 JPEG/PNG/WebP 魔数；`BilibiliVideoClient` 复用 2 MiB 上限、`DeezerArtistId` 点号边界匹配；`FfmpegAudioDecoder` 锁定 `protocol_whitelist=file`；`OnnxMdxSeparator` CPU 预留 2 核且 `Dispose` 上限 2 秒；`App` 接入未捕获异常日志与 2 秒曲库抢救保存。
  - **全量验证**：`Vesper.Core.Checks` **555/555**、`--monitoring-checks` **44/44**、`Release x64` & `Release ARM64` **0w/0e**、`VESPER_SINGING_CHECK_PATH` **77/77**。

## 从这里接续

- 当前位于 `main`：已完成 **2026-12-06 `/grill-me` 设计定稿（待实现）**，覆盖三项体验增强——**待播行内分离进度与全屏分离等待画面**（[M03](docs/modules/M03.md)、[M04](docs/modules/M04.md)）、**左下角后台任务优先级与点击 Flyout 浮层**（[M01](docs/modules/M01.md)）、**AI 模型管理独立子页**（[M08](docs/modules/M08.md)）。下一步从 `main` 切新功能分支编码实现上述三项，并在后续集中整理设置页层级分类；复核其余长期项后发布 `0.2.0` 并推进 Phase 5。
- 明确暂缓 / 搁置：O4.3 升降调音质优化（先搁置）、独立进程隔离分离、M06 手机点歌（首版不做）。

## 规则入口

- **开发计划**：[开发计划](docs/开发计划.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/` 与 `third_party/` 默认不读）
