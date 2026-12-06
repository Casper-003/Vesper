# Vesper

面向 Windows 的家庭 KTV 软件，采用 C#、.NET、WinUI 3、MVVM 与 Fluent。首版以本地曲库为基础，完成找歌、排队与演唱；后续手机点歌采用局域网网页。

当前已发布 `v0.1.1-beta.1`（完成核心本地闭环与 KTV 音频能力）：真 Mica 无外框壳、首页 `0.382` 大横栏与上划落位 `16:9` 演唱入口、左括号式右侧双栏、全站零阻断切页与缩略图缓存、曲库/收藏/搜索/详情/艺人专辑页、详情内嵌预览、本地视频与 `folia-major` 全屏歌词舞台、全屏统一右侧抽屉、统一 float32 混音与 WASAPI 共享低延迟/独占混音、实时人声混响与防啸叫保护，以及 DirectML 离线 AI 伴奏分离与三档导唱。后续体验增强与 Phase 5 / MSIX 上架路线详见 [开发计划](docs/开发计划.md)。

## 文档入口

| 本次需要 | 文档 |
| --- | --- |
| AI 开工约定 | [AGENTS.md](AGENTS.md) |
| 当前状态与下一步 | [接续摘要](Vesper_项目记忆.md) |
| 今后开发计划与演进路线 | [开发计划](docs/开发计划.md) |
| 模块索引与协作模板 | [模块索引](docs/模块划分.md)，按需打开 `M01–M08` |
| 构建、测试、源码定位与故障排查 | [开发与调试](docs/开发与调试.md) |
| 当前阶段检查证据与人工清单 | [验证记录](docs/验证记录.md) |
| 搜索数据契约、算法和工程目标 | [本地搜索规格](docs/本地搜索引擎实施要求.md) |

默认读取 **AGENTS → 接续摘要 → 本次相关模块**，不通读所有文档。`docs/archive/` 为历史验证与旧草图归档（[归档说明](docs/archive/README.md)），开工默认不读；设计、实现与验收分别记录，更早流水通过 Git 追溯。

## 开始开发

```powershell
git clone https://github.com/Casper-003/Vesper.git
```

使用 Visual Studio 打开 `Vesper.slnx`，将 `Vesper.App` 设为启动项目，选择 x64 与 Unpackaged 配置。命令行构建及数据/控件检查见 [开发与调试](docs/开发与调试.md)。

每人/每台电脑使用独立克隆。分支、身份与同步约定见 AGENTS；个人曲库、录音、缓存、凭据和本机配置不入库。

## 许可证与源码

- 本项目整体以 **GNU Affero General Public License v3.0（AGPL-3.0）** 开源发布，详见根目录 [LICENSE](LICENSE)；Vesper 原有自研代码保留原版权声明（Copyright (c) 2026 Casper），在与 AGPL-3.0 组件整合分发时适用 AGPL-3.0。
- 全屏歌词视觉舞台集成自 [chthollyphile/folia-major](https://github.com/chthollyphile/folia-major)（AGPL-3.0，位于子模块 `third_party/folia-major`），Vesper 适配层源码位于 `src/Vesper.FoliaStage/`，可通过 `scripts/build-folia-stage.ps1` 从对应源码重新构建至 `src/Vesper.App/Assets/FoliaStage/`。
- 其他第三方组件（`Lyricify.Lyrics.Helper`、ToolGood.Words、AnimCJK 笔顺数据）许可分别保留于 `src/*/ThirdParty/` 及 `Assets/FoliaStage/licenses/`；媒体文件及曲库内容不适用上述软件许可。

拉取完整对应源码（含子模块）：

```powershell
git clone --recurse-submodules https://github.com/Casper-003/Vesper.git
```
