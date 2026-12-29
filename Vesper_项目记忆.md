# Vesper 接续摘要

更新：2026-12-29。默认只补读本摘要；按任务读单个相关模块，批次路线与候补收容池见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- `0.2.0` 已在 `main` 完成 `D1–D4` 并**提交 Microsoft Store 审核中**（`main` 冻结保护，供审核反馈热修）；当前开放人工项仅 `B2` 真跨版本原地覆盖实测。
- **2026-12-28 在 `dev/0.3.0` 开启 `0.3.0` 实用主义迭代（`WIP = 1`，每批开工前必先 `/grill-me` 锁规）**：转向 WinUI 3 原生控件 × FlClash 高密度卡片 × Apple Music 简洁多列列表，艺人／专辑保留 `0.382` 大字横栏，曲库／收藏保留收敛版纯透明英文大字页头（`Library`/`Favourites`）。

## 从这里接续（`0.3.0` `dev/0.3.0` 串行序列）

- **`0.2.0`（`main` 冻结 · 审核中）**：~~批次 A (`v0.1.3`)~~ → ~~批次 B (`v0.1.4`)~~ → ~~批次 C (`v0.1.5`)~~ → 批次 D（~~`D1`~~/~~`D2`~~/~~`D3`~~ 已销账，`D4` 已提审等待回传）。
- **`0.3.0`（`dev/0.3.0` 当前激活）**：
  1. **`E1`（当前激活 · `Casper-003/e1-ui-refresh` 已有 `12-28` 初版提交，2026-12-29 `/grill-me` 修订锁规，待在 Orca 协同收口实现与验收）**：DPI 自适应缝隙、曲库／收藏纯透明收敛英文大字 `Library`/`Favourites`、搜索／设置 `48px` 中文加粗顶栏、滚动条自动隐藏（Issue `#27`）、全局五角星、最左星标＋序号、加宽行高亮与等大 `+`、含作曲家扩展列与行内链接、比例拖列宽与设置页列管理（[M01](docs/modules/M01.md)／[M02](docs/modules/M02.md)）。
  2. **`E2`（待 `/grill-me`）**：首页 FlClash 风格 WinUI 3 实用 Bento 仪表盘重构（[M01](docs/modules/M01.md)）。
  3. **`E3`（待 `/grill-me` · Issue `#24`）**：演唱窗口独立 / 置顶小窗播放（[M04](docs/modules/M04.md)）。
  4. **`E4+`（候补）**：`O5.1` ASIO、`O5.2-ext` 舞台频谱／字幕、`O5.3` 曲库进阶体验、M06 手机点歌与「创作」页。

## 规则入口

- **规划与索引**：[开发计划](docs/开发计划.md)、[模块划分](docs/模块划分.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/`、`third_party/`、`M06.md`、`M08-分离模型参数.md` 默认不读）
