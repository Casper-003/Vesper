# Vesper 接续摘要

更新：2026-12-04。默认只补读本摘要；模块规格按需查阅，今后演进路线与待做计划见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已合入 `main`（`950694a`）：三层 Fluent 画布与窗口材质设置、首页 `0.382` 大横栏、非首页右侧左括号双栏（可联动与图钉固定）、9 层双态图标与系统托盘、导航/搜索/详情/曲库/多源歌词、`folia-major` 全屏歌词舞台、Phase 3.5（后台图像重构与零阻断切页）、Phase 4A（`VocalReverb` 立体声混响＋全屏右侧三选项卡抽屉与底栏自定义）及 Phase 4A+（`HowlingProtector` 零 GC 三层防啸叫、5 项可自定义全屏快捷键、`•••` 常驻入口、全站 `FluentMediaIcons` 升级，均已实机验收通过）。
- **Phase 4B（2026-12-04 已完成编码与全套自动验证，位于分支 `Casper-003/phase4bc-audio-engine`，待实机验收）**：
  - **O4.4 统一 float32 混音与内置 FFmpeg**：进程内 `FFmpeg.AutoGen 8.1.0` 直调 BtbN LGPL 8.1.3 4 个核心音频 DLL（`win-x64 + win-arm64` 由 `scripts/fetch-ffmpeg.ps1` SHA-256 校验拉取不入库），`WasapiAudioEngine` 统一接管全应用音频（演唱伴奏＋试听预览＋耳返）、按需启停、播中热切与输入/输出/模式持久化，**解锁首页 WASAPI 独占混音**；MV 静音硬解跟随音频主时钟同步，异常文件自动回退系统兼容解码并提示，曲库扩充 `.ogg/.opus/.ape/.wma/.aac/.webm`。
  - **O4.3 伴奏实时升降调**：基于 `SoundTouch.Net 2.3.2` 实现 `±6` 半音实时保速变调与一键归零，支持「记住本曲音调」与 0 半音零延迟直通。
  - **O4.1a 原/伴唱与本地伴奏归并**：支持 MKV/MP4 多音轨切轨、左右声道切换（`~80ms` 平滑交叉淡入淡出）、扫描期同目录伴奏后缀自动归并（孤立伴奏保留入库）、详情页「伴奏」区块与全屏抽屉手动关联/解除，以及「本曲记忆优先、未记新歌沿用本场偏好（不跨曲套单声道）」策略。
  - **抽屉与底栏**：调音分页按「原/伴唱 → 伴奏升降调 → 音量 → 耳返与防护 → 人声混响」重排；底栏新增「原/伴唱」（默认显示）与「升降调」（默认隐藏）快捷按钮。
  - **已过自动验证**：Debug/Release x64 & Release ARM64 0w/0e、`Vesper.Core.Checks` 506/506、`--monitoring-checks` 44/44、`SingingCheck` 57/57、`PlaybackCheck` 14/14、`PreviewCheck` 11/11、`QueueCheck` 8 轮 / 22 转场、`MonitoringCheck` / `MonitoringInitCheck` 全过。

## 从这里接续

- 当前位于分支 `Casper-003/phase4bc-audio-engine`（自 `main` `950694a` 切出）：Phase 4B 已本地提交，**等待 Casper 完成 4B 实机听感／音画同步／独占混音人工验收**；通过后在同一分支推进 **Phase 4C**（O4.1b 基于 `models/Vesper.Separator.Lab` 的 DirectML AI 离线分离、`KARA_2`/`Inst_HQ_4`、C 盘固定模型＋可迁移后台全量迁盘的 2 GB LRU 单轨 FLAC 缓存、0 ms 三档导唱切换「纯伴奏 / 弱导唱 25% / 原唱」），全部通过后再合入 `main`。
- 明确暂缓 / 搁置：M06 手机点歌（首版不做）、一级导航「创作」、快速跨行高亮迟钝、整库 B 站 MV 自动爬虫。

## 规则入口

- **开发计划**：[开发计划](docs/开发计划.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/` 与 `third_party/` 默认不读）
