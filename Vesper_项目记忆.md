# Vesper 接续摘要

更新：2026-12-03。默认只补读本摘要；模块规格按需查阅，今后演进路线与待做计划见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已接入：三层 Fluent 画布与窗口材质设置（自动：Win11 `Mica Alt/Base`、Win10 低饱和中性 `VesperAcrylicBackdrop`；设置页支持 自动／Acrylic／纯色）、四角 `8px` 静态圆角画布（`BrowserCanvasBackgroundBrush`＋`1px` 描边）、首页 `0.382` 大横栏（`16:9` 舞台双态＋左 Win11 原生 2 组 6 条列表＋右吸顶 `List`＋空库引导）、非首页右侧左括号双栏（默认分开拉出：单开通透磨砂浮盖／双开挤压／设置页可选联动＋右上角演唱小窗图钉跨启动固定）、9 层像素对齐双态品牌图标（含高对比深底银白 `VesperMono.ico`）与系统托盘（右键「退出」）、导航历史、搜索即时切页与全站图片补齐、详情前台预览、曲库/扫描/收藏/联网资料与多源歌词（含团体艺人横栏＋离线人物识别与网易云/VocaDB 扩展）、本地视频演唱与 `folia-major` 全屏歌词舞台＋Fluent 播控/实时调音 Flyout。
- **2026-12-01 构建与自动检查**：Debug x64 0w/0e、`Core.Checks` 453/453、`COLOR`(31/31)/`QUEUE`/`NAV` 全过，`OverviewFeedbackChecks`（4px 间距与 0 布局微探）通过；Win11 Mica 真机实测、真机出图速度、全站零阻断体感、键鼠与音频仍待人工验收（`SearchEntryChecks` 留 1 项 11-16 旧断言未改写；`OverviewBackground` 创作页 280ms 边栏动画收尾偶现超时）。
- **Phase 3.5 已接入（待人工验收）**：启动读完 `library.json` 即放行＋后台目录扫描、`PageLoading` 切页遮罩彻底移除、拆滚动双层防抖＋邻屏预取＋甩滚取消＋`120ms` 轻淡入、`ArtworkDiskCache` 前台 4 路/后台 2 路让路门＋128px 磁盘轻缩略图、按源共享 512 LRU＋48 专辑/艺人 LRU＋艺人分析落盘、详情 `DetailCover` 渐进升清、待播缩略图化及视口插队/启动静默预热（规则见 [M02](docs/modules/M02.md)）。
- **下一里程碑（待实现）**：**Phase 4**（**2026-12-01 `/grill-me` 定稿，待实现**：全屏统一右侧抽屉与底栏自定义、混响、原伴唱与一站式离线分离〔仅下纯模型权重以符合商店规范〕、升降调、统一 float32 混音与录音干声分流预留，规则已写入 [M04](docs/modules/M04.md)/[M08](docs/modules/M08.md)）→ **Phase 5**（后端收敛、遗留评估与首发打包验收；**2026-12-03 `/grill-me` 定稿** Microsoft Store MSIX 主发行＋应用内增量更新＋GitHub 便携 ZIP 兜底方案，含 1.0 发布前 Partner Center 操作提醒，细则见 [开发计划](docs/开发计划.md)）。

## 从这里接续

- 当前位于 `main`（已包含 Phase 3.5 源码、2026-12-03 分发与更新规划文档，以及窗口材质/三层画布/右侧栏分开拉出与图钉固定/高对比单色托盘图标优化）：下一步请用户在 Win10/Win11 实机验收并定稿 → 再建分支 `Casper-003/phase4-audio-core` 分步实施 **Phase 4**（**1.0 发布前提醒**用户处理 Partner Center 草稿 `DS5Ambilight` 并新建 `Vesper` 应用标识）。
- 明确暂缓 / 搁置：M06 手机点歌（首版不做）、一级导航「创作」、快速跨行高亮迟钝、整库 B 站 MV 自动爬虫。

## 规则入口

- **开发计划**：[开发计划](docs/开发计划.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/` 与 `third_party/` 默认不读）
