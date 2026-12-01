# Vesper 接续摘要

更新：2026-11-30。默认只补读本摘要；规则按需查相关模块，当前总路线图见 [M09](docs/modules/M09.md)，显式问题清单见 [问题汇总](docs/问题汇总.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已接入：真 Mica 无外框壳与 `0.382` 透明消融大横栏、首页上划落位 `16:9` 舞台（矢量 Vesper Logo 空态）＋左 Win11 原生 2 组 6 条列表＋右吸顶待播＋空库顶部导歌引导、非首页左括号式右侧双栏（常态弱提示角标＋固定联动）、导航历史、搜索即时切页、详情前台预览、曲库/扫描/收藏/联网资料与多源歌词、本地视频演唱与 `folia-major` 全屏歌词舞台＋底栏实时调音 Flyout。
- **2026-11-30 完成并验证**：①重构 9 层像素对齐 `Vesper.ico` 与双态 `VesperMono.ico`，接入 `SetTaskbarIcon(256)`/`SetTitleBarIcon` 修复清晰度；②完成 [M09](docs/modules/M09.md) **Phase 3（O3.1–O3.4）全量实现**（Mica 四角圆角画布、紧凑顶栏、全站爱心/Fluent 按钮、系统托盘驻留、Fluent 播控栏、`FoliaFluidBackground` 5 层渐变）；③完成 **艺人详情大横栏平铺＋离线人物识别自适应排版、多源扩展与搜索页图片补齐**——团体走无小圆头像大横栏（`FaceDetector`＋显著性智能缩放与左右羽化＋低分辨盒式模糊背景延展，单人保留小圆头像，未知按宽高比兜底）；打开艺人页优先按需刷新（v3）；接入网易云（`netease`）与 VocaDB（`vocadb`）图源及按精确名多源发现；新增 `ArtistNameSplitter` 拆分多艺人同时保护 `AC/DC` 等斜杠乐队；补齐搜索页艺人/专辑/歌曲封面；底部 `InfoBar` 支持手动关闭且瞬态提示 4.5s 自动消失——Debug x64 0w/0e、`Core.Checks` 443/443、`ARTWORK`(17/17)/`COLOR`(31/31)/`PAGE`(25/25) 全过（`SEARCH` 22/23，留 1 项 11-16 旧 `SearchEntryChecks` 断言未改写）。
- 未接入（下一里程碑）：[M09](docs/modules/M09.md) **Phase 4**（原/伴唱切换、实时人声混响、伴奏升降调与统一 float32 软件混音管线）→ **Phase 5**（后端收敛、遗留缺口评估与首发打包验收）。

## 从这里接续

- 当前位于 `main`（已合并 `homepage-rebuild`）：已完成 GitHub 预发布版（`v0.1.0-beta.1`）`win-x64` 与 `win-arm64` 双架构本地打包配置（版本号与设置页显示、曲库路径定型为 `%LocalAppData%\Vesper\library.json` 并保留旧 `Prototype` 自动迁移、`PRIVACY.md`、`scripts/package-github.ps1` 与 Draft Release workflow），已完成验证并同步至 `origin/main`（本地 `dist/` 双架构便携包待手动上传 GitHub Release）；下一步推进实机验收或 [M09](docs/modules/M09.md) **Phase 4**（O4.1–O4.4 KTV 音频内核）。
- 明确暂缓 / 搁置：M06 手机点歌（首版不做）、一级导航「创作」、快速跨行高亮迟钝、整库 B 站 MV 自动爬虫。

## 规则入口

- [M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)
- [M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)、[M09 开发计划](docs/modules/M09.md)
- 按需工具文档：[问题汇总](docs/问题汇总.md)、[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/` 与 `third_party/` 默认不读）
