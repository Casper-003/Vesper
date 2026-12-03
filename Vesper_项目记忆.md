# Vesper 接续摘要

更新：2026-12-03。默认只补读本摘要；模块规格按需查阅，今后演进路线与待做计划见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已接入：三层 Fluent 画布与窗口材质设置（自动：Win11 `Mica Alt/Base`、Win10 低饱和中性 `VesperAcrylicBackdrop`；设置页支持 自动／Acrylic／纯色）、四角 `8px` 静态圆角画布（`BrowserCanvasBackgroundBrush`＋`1px` 描边）、首页 `0.382` 大横栏（`16:9` 舞台双态＋左 Win11 原生 2 组 6 条列表＋右吸顶 `List`＋空库引导）、非首页右侧左括号双栏（默认分开拉出：单开通透磨砂浮盖／双开挤压／设置页可选联动＋右上角演唱小窗图钉跨启动固定）、9 层像素对齐双态品牌图标（含高对比深底银白 `VesperMono.ico`）与系统托盘（右键「退出」）、导航历史、搜索即时切页与全站图片补齐、详情前台预览、曲库/扫描/收藏/联网资料与多源歌词（含团体艺人横栏＋离线人物识别与网易云/VocaDB 扩展）、本地视频演唱与 `folia-major` 全屏歌词舞台＋Fluent 播控/实时调音 Flyout。
- **Phase 3.5（2026-12-03 已人工验收通过）**：启动读完 `library.json` 即放行＋后台目录扫描、`PageLoading` 切页遮罩移除、拆滚动双层防抖＋邻屏预取＋`120ms` 轻淡入、`ArtworkDiskCache` 前台 4 路/后台 2 路让路门＋128px 磁盘轻缩略图、按源共享 512 LRU＋48 专辑/艺人 LRU＋艺人分析落盘、详情渐进升清与待播缩略图化（规则见 [M02](docs/modules/M02.md)）。
- **Phase 4A（2026-12-03 已实机验收通过）**：分支 `Casper-003/phase4-audio-core` 完成 **O4.2 立体声人声混响**（零 GC `VocalReverb`＋`WasapiMonitoring` 真立体声输出＋首页「调音」组第 4 条「混响」＋持久化）与 **O4.0 全屏统一右侧深色亚克力抽屉**（「调音 / 歌词与效果」分页、接管 Folia 样式与背景、即时偏移、搜词编辑与底栏快捷按钮自定义）；Debug x64 0w/0e、`Core.Checks` 466/466、`MonitoringChecks` 29/29、`SingingCheckWindow` 32/32 全过。
- **下一里程碑（2026-12-03 `/grill-me` 四段式定稿）**：**Phase 4A+**（零 GC 实时防啸叫保护）→ **Phase 4B**（O4.4 统一 float32 混音＋内置 `x64+arm64` FFmpeg 解码＋O4.3 `±6` 半音升降调＋O4.1a 多音轨/声道/本地伴奏自动归并）→ **Phase 4C**（O4.1b 基于 `Vesper.Separator.Lab` 的 DirectML AI 离线分离、`KARA_2`/`Inst_HQ_4`、单轨 FLAC 2 GB LRU 缓存（支持自定义缓存盘符）与 0 ms 无级导唱）→ **Phase 5**（独占/ASIO、爬取瘦身与 Microsoft Store MSIX 发布，细则见 [开发计划](docs/开发计划.md)）。

## 从这里接续

- 当前位于分支 `Casper-003/phase4-audio-core`（含 Phase 4A 实机验收代码与 4A+/4B/4C 定稿文档改动；Partner Center 旧草稿 `DS5Ambilight` 已于 2026-12-03 删除）：待核对 Git 提交身份并提交本阶段成果后，立即开工 **Phase 4A+**（实时防啸叫保护，规则见 [M08](docs/modules/M08.md) / [M04](docs/modules/M04.md)）。
- 明确暂缓 / 搁置：M06 手机点歌（首版不做）、一级导航「创作」、快速跨行高亮迟钝、整库 B 站 MV 自动爬虫。

## 规则入口

- **开发计划**：[开发计划](docs/开发计划.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/` 与 `third_party/` 默认不读）
