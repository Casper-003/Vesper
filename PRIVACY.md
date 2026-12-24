# Vesper 隐私政策 / Privacy Policy

更新日期 / Last Updated: 2026-12-24

## 中文说明

Vesper 是一款面向 Windows 的开源本地家庭 KTV 软件（GNU AGPL-3.0）。我们不设账号体系，不收集任何个人身份信息，也不包含遥测、广告或行为统计 SDK。

### 1. 本机数据与媒体文件
- **本地曲库与录音/演唱**：您添加到曲库的音频、视频文件，以及麦克风实时输入仅在您的设备上本地处理，**不会上传**到 Vesper 或任何第三方服务器。
- **本机存储位置**：
  - 便携版（Portable）在 `%LocalAppData%\Vesper\` 下保存必要运行文件；
  - **Microsoft Store（MSIX）打包版**中，**全部**应用数据均显式保存在系统分配的独立应用沙盒内（`LocalFolder` 保存 `library.json` 与 `shell-preferences.json`；`LocalCacheFolder` 保存 `Artwork\`、`WebView2\`、`Models\`、`SeparatedCache\` 与 `logs\`）。若本机此前曾使用过便携版，首次启动商店版时会单向只读复制继承既有曲库与偏好，之后互不写回。卸载商店版会由 Windows 自动清空整个应用沙盒（全新安装卸载后不残留 `AppData\Local\Vesper`），**绝不会修改或删除您硬盘上的本地音乐文件夹，亦不触碰既有便携版数据**。
  - 具体运行文件包括：
    - `library.json`：您手动添加的曲库目录路径、歌曲元数据缓存、收藏与待播列表；
    - `shell-preferences.json`：主题、托盘驻留、音量与界面偏好；
    - `Artwork\`：本地下载的封面与艺人资料缓存；
    - `Models\` 与 `SeparatedCache\`：用户主动下载的本地 AI 伴奏分离模型与离线伴奏缓存（可在设置页自定义迁移或一键清空）；
    - `Updates\`：仅在便携版用户确认执行应用内更新时临时存放下载的安装包与校验文件，更新完成后自动清理（商店版不使用此目录）；
    - `WebView2\` 与 `logs\`：全屏歌词舞台内置 WebView2 运行时数据与本地未处理异常排障日志。

### 2. 联网查询说明
当曲库联网补全开启或您主动搜索歌词、艺人/歌曲资料时，Vesper 会向以下公开第三方服务发送仅包含**歌名、艺人名、专辑名或时长**的查询请求，以获取元数据、封面、艺人介绍或歌词文本：
- MusicBrainz / Cover Art Archive
- Wikidata / Wikimedia Commons
- Deezer / VocaDB
- LRCLIB
- 网易云音乐 / QQ 音乐 / 酷狗（公开检索接口）

上述请求遵循标准 HTTPS/HTTP 通信机制，目标服务端可能会按其各自隐私政策接收常规网络请求信息（如 IP 地址与 `User-Agent`）。Vesper 不运营任何自有收集服务器。

- **应用更新检查与下载（Microsoft Store 版）**：当您通过 Microsoft Store 安装 Vesper（`Vesper KTV`）时，应用更新仅通过 Microsoft Store 官方渠道及系统商店接口（`Windows.Services.Store.StoreContext`）进行检查与增量分发，遵循 Microsoft 隐私声明；商店版不请求 GitHub Releases 接口，亦不运行便携版外部更新助手。开启设置页「离线模式」后，应用内自动更新检查同样会被拦截。
- **应用更新检查与安装包下载（便携版 / Portable）**：当未开启设置页「离线模式」且开启「启动时自动检查更新」（默认开启，可随时关闭），或您在设置页手动点击「检查更新」时，Vesper 会向 GitHub Releases 公开接口（`https://api.github.com/repos/Casper-003/Vesper/releases/latest`）发送只读 HTTPS 请求，仅用于获取最新正式版版本号与更新说明，**不发送任何设备标识、硬件指纹、曲库内容或使用遥测**。仅在您主动点击「立即更新」确认后，Vesper 才会从 GitHub Releases 下载对应架构的便携版压缩包及其 SHA-256 校验文件并在本机完成校验。开启「离线模式」后，所有自动联网查询与更新检查均会被拦截。
- **可选本地 AI 伴奏模型下载**：AI 伴奏分离完全在您的设备本地离线推理；仅当您在首页或设置页主动点击下载伴奏模型时，Vesper 才会从公开模型托管源／镜像拉取对应 ONNX 权重文件并在本地做 SHA-256 完整性校验。开启「离线模式」后将拦截所有模型下载请求。

### 3. 系统权限用途
- **麦克风权限（`microphone`）**：仅用于本机实时麦克风电平检测、防啸叫处理与低延迟返听／混音，音频数据不离开本机。
- **桌面完全信任与本地文件访问（`runFullTrust`）**：仅用于读取您主动选择添加的本地音视频曲库目录、调用低延迟 WASAPI 音频引擎、执行本地 ONNX／DirectML 离线伴奏分离及系统托盘驻留；不自动扫描未授权路径，亦不注册桌面快捷方式、开机自启或资源管理器右键菜单。
- **网络访问（`internetClient`）**：仅用于按需获取上述歌曲资料、封面与歌词、对应分发渠道的更新检查（Microsoft Store 渠道或便携版 GitHub Releases 只读检查）、用户确认后的便携更新包／可选 AI 模型下载，以及用户主动点击的开源主页外链。

### 4. 联系方式
如有隐私或开源合规相关问题，请通过 GitHub 仓库提交 Issue：
https://github.com/Casper-003/Vesper/issues

---

## English

Vesper is an open-source local home KTV application for Windows (GNU AGPL-3.0). Vesper has no user accounts, no telemetry or analytics SDKs, and does not collect personal data.

### 1. Local Data & Media
- **Media & Microphone Audio**: Your local audio/video files and microphone input are processed strictly on your device and are **never uploaded** to Vesper or third-party servers.
- **On-Device Storage**:
  - The Portable edition stores runtime files under `%LocalAppData%\Vesper\`.
  - In the **Microsoft Store (MSIX)** edition, **all** app state and caches are stored explicitly inside the package sandbox (`LocalFolder` for `library.json` and `shell-preferences.json`; `LocalCacheFolder` for `Artwork\`, `WebView2\`, `Models\`, `SeparatedCache\`, and `logs\`). If prior portable-edition data exists on the device, first launch performs a one-time read-only copy into the Store sandbox and never writes back to `%LocalAppData%\Vesper\`. Uninstalling the Store app cleanly removes its entire sandbox (leaving zero `AppData\Local\Vesper` residue on a clean PC) and **never modifies or deletes your local music folders or existing portable data**.
  - Stored local files consist of:
    - `library.json` (user-selected folder paths, track metadata cache, favorites, and queue);
    - `shell-preferences.json` (UI, tray, and audio preferences);
    - `Artwork\` (cached cover art and artist images);
    - `Models\` & `SeparatedCache\` (optional user-downloaded local AI separation models and offline accompaniment FLAC cache, configurable or clearable in Settings);
    - `Updates\` (temporary staging folder used only when a portable-edition user explicitly confirms an in-app update download; cleaned up automatically after applying; unused by the Microsoft Store edition);
    - `WebView2\` & `logs\` (runtime data for the fullscreen lyrics stage and local crash diagnostics).

### 2. Network Requests
When fetching song metadata, cover art, artist profiles, or lyrics, Vesper sends search queries containing only **track titles, artist/album names, or track durations** to public third-party endpoints:
- MusicBrainz / Cover Art Archive
- Wikidata / Wikimedia Commons
- Deezer / VocaDB
- LRCLIB
- NetEase Cloud Music / QQ Music / KuGou (public search endpoints)

These standard HTTP/HTTPS requests expose normal network headers (such as IP address and `User-Agent`) directly to those respective services under their own privacy policies. Vesper operates no data-collection backend.

- **Update Checks & Delivery (Microsoft Store Edition)**: When installed from Microsoft Store (`Vesper KTV`), app updates are checked and delivered exclusively through Microsoft Store (`Windows.Services.Store.StoreContext`) under the Microsoft Privacy Statement. The Store edition does not query GitHub Releases or run the portable updater helper, and honors the in-app "Offline Mode" switch.
- **Update Checks & Package Downloads (Portable Edition)**: Unless "Offline Mode" is enabled or automatic update checks are turned off in Settings (or when you explicitly click "Check for Updates"), Vesper sends a read-only HTTPS GET request to the public GitHub Releases API (`https://api.github.com/repos/Casper-003/Vesper/releases/latest`) solely to read the latest stable release tag and release notes. **No device identifier, hardware fingerprint, library list, or usage telemetry is transmitted.** Update archives and their SHA-256 checksum files are downloaded from GitHub Releases only after you explicitly click "Update Now" and are verified locally before applying. Enabling "Offline Mode" blocks all automatic network lookups and update checks.
- **Optional Local AI Separation Model Downloads**: AI vocal/accompaniment separation runs entirely offline on your device. Only when you explicitly trigger a model download in the app does Vesper fetch ONNX model weights from public model hosting / mirrors and verify their SHA-256 checksums locally. Enabling "Offline Mode" blocks model downloads.

### 3. Permissions
- **Microphone (`microphone`)**: Used solely for local real-time voice level metering, feedback suppression, monitoring, and audio mixing; microphone audio never leaves your device.
- **Full Trust Desktop Execution & Local Files (`runFullTrust`)**: Used solely to read music/video directories explicitly selected by the user, drive low-latency WASAPI audio monitoring/mixing, run local ONNX/DirectML offline accompaniment separation, and support optional system tray residency. Vesper never creates desktop shortcuts, startup tasks, or Explorer context menu entries.
- **Internet (`internetClient`)**: Used solely for on-demand metadata/artwork/lyrics lookups, edition-appropriate update checks (Microsoft Store or read-only GitHub Releases for Portable), user-confirmed portable update or optional AI model downloads, and user-initiated links.

### 4. Contact
For privacy or licensing questions, please open an issue at:
https://github.com/Casper-003/Vesper/issues
