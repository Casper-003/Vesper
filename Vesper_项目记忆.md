# Vesper 接续摘要

更新：2026-12-06。默认只补读本摘要；按任务读单个相关模块，今后路线见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已发布 `v0.1.1-beta.1` 于 `main`；Phase 3.5（零阻断切页与缩略图缓存）、Phase 4A/4A+/4B/4C（统一右侧抽屉、实时混响与防啸叫、FFmpeg 解码与统一 float32 混音、WASAPI 独占混音、DirectML 离线 AI 伴奏分离与三档导唱）及 2026-12-06 第一、二批健壮性与安全边界加固**均已通过全套自动检查与实机人工验收并推送至 `origin/main`**（检查明细见 [验证记录](docs/验证记录.md)）。

## 从这里接续

- 当前位于 `main`：下一步从 `main` 切新功能分支，实现 **2026-12-06 `/grill-me` 已定稿的三项体验增强**：
  1. **待播行内分离进度与全屏分离等待画面**（[M03](docs/modules/M03.md)、[M04](docs/modules/M04.md)）；
  2. **左下角后台任务优先级与点击 Flyout 浮层**（[M01](docs/modules/M01.md)）；
  3. **AI 模型管理独立子页**（[M08](docs/modules/M08.md)）。
- 上述三项完成后集中整理设置页层级分类，复核长期项后发布 `0.2.0` 并推进 Phase 5。
- **明确搁置 / 暂缓**：O4.3 升降调音质优化（已编码、听感搁置）、独立进程隔离分离、M06 手机点歌（首版不做）。

## 规则入口

- **规划与索引**：[开发计划](docs/开发计划.md)、[模块划分](docs/模块划分.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/`、`third_party/`、`M06.md`、`M08-分离模型参数.md` 默认不读）
