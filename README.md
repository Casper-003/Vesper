<div align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="src/Vesper.App/Assets/VesperLogo.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/readme/vesper-logo-light.svg">
    <img alt="Vesper Logo" src="docs/assets/readme/vesper-logo-light.svg" width="96">
  </picture>

  <h1>Vesper</h1>

  <p>面向 Windows 的本地家庭 KTV 软件 —— 本地找歌 · 智能排播 · 离线 AI 伴奏 · 全屏真好唱</p>

  <p>
    <a href="https://apps.microsoft.com/detail/9NMDTF6BWJFN">
      <img alt="Microsoft Store" src="https://img.shields.io/badge/Microsoft%20Store-Vesper%20KTV-0078D4?logo=microsoftstore&logoColor=white">
    </a>
    <a href="https://github.com/Casper-003/Vesper/releases/latest">
      <img alt="Latest Release" src="https://img.shields.io/github/v/release/Casper-003/Vesper?label=Release&color=7c4dff">
    </a>
    <img alt="Platform" src="https://img.shields.io/badge/Windows-10%20%2F%2011%20(x64%20%7C%20ARM64)-0078D4">
    <img alt="Stack" src="https://img.shields.io/badge/.NET%2010-WinUI%203%20%C2%B7%20Fluent-512BD4">
    <a href="LICENSE">
      <img alt="License" src="https://img.shields.io/badge/License-AGPL--3.0-2e7d32">
    </a>
  </p>

  <p>
    <a href="#功能亮点">功能亮点</a> ·
    <a href="#界面预览">界面预览</a> ·
    <a href="#下载与快速上手">下载与快速上手</a> ·
    <a href="#文档入口">文档入口</a> ·
    <a href="#开始开发">开始开发</a> ·
    <a href="#许可证与源码">许可证与源码</a>
  </p>
</div>

![Vesper KTV 主界面总览：Windows 本地家庭 KTV 与队列预分离进度](docs/store/screenshots/01-hero-overview.png)

> 当前正式版本 **`v0.2.0`** 已上线 **[Microsoft Store（Vesper KTV）](https://apps.microsoft.com/detail/9NMDTF6BWJFN)** 并同步发布 **[GitHub Releases 便携版](https://github.com/Casper-003/Vesper/releases/latest)**（基于 C# / .NET 10 / WinUI 3 / MVVM / Fluent），已打通本地曲库、智能排播、DirectML 离线 AI 伴奏分离、Folia 全屏歌词舞台、原生 `Signalsmith Stretch` 实时升降调、Win11 分层设置、低延迟混音与双模式应用内更新（`StoreContext` / GitHub Releases）；后续演进规划详见 [开发计划](docs/开发计划.md)，隐私说明见 [PRIVACY.md](PRIVACY.md)。

## 功能亮点

- **本地曲库与极速找歌**：导入本地音频与视频目录，自动整理歌手、专辑与封面（支持同专辑共享与离线模式），内置拼音与首字母毫秒级检索、收藏管理及详情内嵌试听预览。
- **智能排播与离线 AI 伴奏分离**：右侧点歌队列支持排序、插播与一键预分离，实时呈现行内分离进度与就绪状态；通过独立进程 DirectML GPU 离线模型生成高质量伴奏（如 KTV 留和声模型），无需上传音频。
- **Folia 全屏流体歌词舞台**：集成 `folia-major` 全屏视觉舞台，背景随专辑封面色彩实时流动，支持逐字/逐行歌词高亮、本地 MV 视频播放与全屏统一右侧抽屉。
- **低延迟 KTV 实时调音**：统一 float32 混音管线与 WASAPI 共享低延迟/独占模式，开唱中随时切换 **纯伴奏 / 弱导唱 / 原唱** 与声道，支持伴奏升降调与按曲记忆、实时耳返、多档人声混响（轻柔 / KTV / 剧场）及防啸叫保护。
- **原生 Windows 11 体验**：真 Mica 无外框设计，后台分离与扫描任务不阻塞前台交互；便携版支持应用内检查更新与差量原地覆盖升级。

## 界面预览

### 离线 AI 伴奏分离

通过独立进程调用 DirectML GPU 在本地完成人声与伴奏分离，音频不上传，开唱中随时切换纯伴奏、弱导唱与原唱。

![Vesper 离线 AI 伴奏分离：DirectML 本地推理与原/伴唱切轨](docs/store/screenshots/02-ai-separation.png)

### 低延迟实时调音

演唱中随时呼出右侧抽屉，一站调节原/伴唱、原生热升降调、人声/伴奏音量、实时耳返与防啸叫及多档混响。

![Vesper 低延迟实时调音抽屉](docs/store/screenshots/03-low-latency-mixer.png)

### 全屏歌词舞台

背景随封面动态取色流动，支持逐字/逐行高亮歌词与本地 MV 全屏播放（歌词界面基于开源项目 `folia-major`）。

![Vesper 全屏歌词舞台（基于开源项目 folia-major）](docs/store/screenshots/04-folia-lyrics-stage.png)

### 本地曲库与搜索

导入本地音视频文件夹后自动整理，支持中文拼音与首字母检索、彻底离线模式及商店版沙盒隔离卸载。

![Vesper 本地曲库与拼音搜索界面](docs/store/screenshots/05-local-library-search.png)

## 下载与快速上手

1. 推荐直接通过 **[Microsoft Store · Vesper KTV](https://apps.microsoft.com/detail/9NMDTF6BWJFN)** 安装（免费微软签名、支持 64KB 块级自动增量更新与沙盒干净卸载）；无商店系统（LTSC / 精简系统）或偏好免安装用户可前往 [GitHub Releases](https://github.com/Casper-003/Vesper/releases/latest) 下载对应架构的便携压缩包（`Vesper-v0.2.0-win-x64.zip` 或 `Vesper-v0.2.0-win-arm64.zip`，已自包含运行时，解压即用，无需单独安装 .NET）。
2. 解压后运行 `Vesper.App.exe`，在「曲库」或「设置」中添加你的本地音乐/视频文件夹。
3. 选歌加入右侧 `List` 队列，需要去人声时可点一键预分离，或直接点击首页右上角入口进入全屏开唱；后续可在设置页直接检查并原地更新便携版。

**运行环境要求**

- **系统**：Windows 10（1809 / 17763 及以上）或 Windows 11（推荐 Windows 11 以获得完整 Mica 视觉效果），支持 `x64` 与 `ARM64`。
- **AI 伴奏分离**：支持 DirectX 12 / DirectML 的显卡；首次使用时在设置页按需下载伴奏模型，也支持手动关联已有本地伴奏文件。
- **音频设备**：兼容常见麦克风与音箱/耳机（外放开麦时建议在调音区开启「防啸叫保护」）。

---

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
- 其他第三方组件（`FFmpeg` LGPL-3.0、`Signalsmith Stretch / Linear` MIT、`ONNX Runtime / DirectML` MIT、`Lyricify.Lyrics.Helper` Apache-2.0、`ToolGood.Words` Apache-2.0、AnimCJK 笔顺数据 Arphic）许可分别保留于 `src/*/ThirdParty/` 及 `Assets/FoliaStage/licenses/`；媒体文件及曲库内容不适用上述软件许可。

拉取完整对应源码（含子模块）：

```powershell
git clone --recurse-submodules https://github.com/Casper-003/Vesper.git
```
