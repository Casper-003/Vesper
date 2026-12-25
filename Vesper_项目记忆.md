# Vesper 接续摘要

更新：2026-12-25。默认只补读本摘要；按任务读单个相关模块，批次路线与候补收容池见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- `v0.1.5` 检查点已于 **2026-12-20 在 `main` 打标发版**（完整封存 Issue `#25` 修复与批次 C 全两项：`C1` 原生 `Signalsmith Stretch` 热移调、`C2` Win11 设置分层钻取与自适应等比居中重构）；当前开放人工项仅 `B2` 真跨版本原地覆盖（`v0.1.4 → v0.1.5`）实测（不阻塞批次 D）。
- **2026-12-12 锁定 `0.2.0` 微软商店首发大计划（范围冻结，`WIP = 1` 串行推进）**：整合四批次打磨完备后以 `0.2.0` 上架 Microsoft Store；新想法一律入 [开发计划](docs/开发计划.md) 候补收容池，严禁中途插队。

## 从这里接续（`0.2.0` 四批次作战序列）

- 当前位于 `main`，按以下四批次严格串行推进：
  1. ~~**批次 A（2026-12-15 打 `v0.1.3` 检查点）**~~：~~`A1`~~（[M01](docs/modules/M01.md)） → ~~`A2`~~（[M03](docs/modules/M03.md)） → ~~`A3`~~（[M04](docs/modules/M04.md)）。
  2. ~~**批次 B（2026-12-16 完结并打 `v0.1.4` 检查点）**~~：~~`B1`~~（[M02](docs/modules/M02.md)／[M01](docs/modules/M01.md)） → ~~`B2`~~ 便携版应用内检查与原地覆盖更新（[M01](docs/modules/M01.md)）。
  3. ~~**批次 C（2026-12-20 完结并打 `v0.1.5` 检查点）**~~：~~`C1`~~ 原生 MIT C++ `Signalsmith Stretch` 热移调（[M08](docs/modules/M08.md)） → ~~`C2`~~ Win11 设置分层钻取与自适应居中重构（[M01](docs/modules/M01.md)）。
  4. **批次 D（当前激活 · 商店上架收官）**：~~`D1` 双模式打包~~（2026-12-24 已销账，`Vesper KTV` / `Casper-3.VesperKTV` / `9NMDTF6BWJFN`，更新提示迁至左下角）→ ~~`D2` 全沙盒隔离与隐私合规~~（2026-12-24 已销账，`LocalFolder`+`LocalCacheFolder` 全沙盒零残留＋首次单向继承）→ ~~`D3` 商店版 `StoreContext` 更新接入~~（2026-12-25 已销账，侧载实机与 CI 门禁通过）→ **`D4` 1 小时真机烤机并提交 Microsoft Store 发布 `0.2.0`（当前激活）**。
- **延后至 `0.3.0+` / 搁置**：ASIO（`O5.1`）、FFT 频谱与曲库进阶评估（`O5.2-ext`/`O5.3`）、新想法候补收容池、M06 手机点歌与「创作」页。

## 规则入口

- **规划与索引**：[开发计划](docs/开发计划.md)、[模块划分](docs/模块划分.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/`、`third_party/`、`M06.md`、`M08-分离模型参数.md` 默认不读）
