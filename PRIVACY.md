# Vesper 隐私政策 / Privacy Policy

更新日期 / Last Updated: 2026-12-15

## 中文说明

Vesper 是一款面向 Windows 的开源本地家庭 KTV 软件（GNU AGPL-3.0）。我们不设账号体系，不收集任何个人身份信息，也不包含遥测、广告或行为统计 SDK。

### 1. 本机数据与媒体文件
- **本地曲库与录音/演唱**：您添加到曲库的音频、视频文件，以及麦克风实时输入仅在您的设备上本地处理，**不会上传**到 Vesper 或任何第三方服务器。
- **本机存储位置**：Vesper 仅在当前 Windows 用户的本地应用数据目录（`%LocalAppData%\Vesper\`，MSIX 打包环境下由系统映射至对应沙盒目录）保存必要运行文件：
  - `library.json`：您手动添加的曲库目录路径、歌曲元数据缓存、收藏与待播列表；
  - `shell-preferences.json`：主题、托盘驻留、音量与界面偏好；
  - `Artwork\`：本地下载的封面与艺人资料缓存；
  - `Updates\`：仅在便携版用户确认执行应用内更新时临时存放下载的安装包与校验文件，更新完成后自动清理；
  - `WebView2\`：全屏歌词舞台内置 WebView2 组件运行时数据。

### 2. 联网查询说明
当曲库联网补全开启或您主动搜索歌词、艺人/歌曲资料时，Vesper 会向以下公开第三方服务发送仅包含**歌名、艺人名、专辑名或时长**的查询请求，以获取元数据、封面、艺人介绍或歌词文本：
- MusicBrainz / Cover Art Archive
- Wikidata / Wikimedia Commons
- Deezer / VocaDB
- LRCLIB
- 网易云音乐 / QQ 音乐 / 酷狗（公开检索接口）

上述请求遵循标准 HTTPS/HTTP 通信机制，目标服务端可能会按其各自隐私政策接收常规网络请求信息（如 IP 地址与 `User-Agent`）。Vesper 不运营任何自有收集服务器。

- **应用更新检查与安装包下载（便携版）**：当未开启设置页「离线模式」且开启「启动时自动检查更新」（默认开启，可随时关闭），或您在设置页手动点击「检查更新」时，Vesper 会向 GitHub Releases 公开接口（`https://api.github.com/repos/Casper-003/Vesper/releases/latest`）发送只读 HTTPS 请求，仅用于获取最新正式版版本号与更新说明，**不发送任何设备标识、硬件指纹、曲库内容或使用遥测**。仅在您主动点击「立即更新」确认后，Vesper 才会从 GitHub Releases 下载对应架构的便携版压缩包及其 SHA-256 校验文件并在本机完成校验。开启「离线模式」后，所有自动联网查询与更新检查均会被拦截。

### 3. 系统权限用途
- **麦克风权限**：仅用于本机实时麦克风电平检测与低延迟返听/混音。
- **文件夹/文件访问**：仅读取您主动选择添加的本地歌曲文件夹。
- **网络访问**：仅用于按需获取上述歌曲资料、封面与歌词、只读检查 GitHub Releases 正式版更新、用户确认后的更新包下载，以及用户主动点击的 GitHub 源码外链。

### 4. 联系方式
如有隐私或开源合规相关问题，请通过 GitHub 仓库提交 Issue：
https://github.com/Casper-003/Vesper/issues

---

## English

Vesper is an open-source local home KTV application for Windows (GNU AGPL-3.0). Vesper has no user accounts, no telemetry or analytics SDKs, and does not collect personal data.

### 1. Local Data & Media
- **Media & Microphone Audio**: Your local audio/video files and microphone input are processed strictly on your device and are **never uploaded** to Vesper or third-party servers.
- **On-Device Storage**: Vesper stores configuration and caches under `%LocalAppData%\Vesper\` (or its virtualized package equivalent when installed via MSIX):
  - `library.json` (user-selected folder paths, track metadata cache, favorites, and queue);
  - `shell-preferences.json` (UI, tray, and audio preferences);
  - `Artwork\` (cached cover art and artist images);
  - `Updates\` (temporary staging folder used only when a portable-edition user explicitly confirms an in-app update download; cleaned up automatically after applying);
  - `WebView2\` (runtime data for the fullscreen lyrics stage).

### 2. Network Requests
When fetching song metadata, cover art, artist profiles, or lyrics, Vesper sends search queries containing only **track titles, artist/album names, or track durations** to public third-party endpoints:
- MusicBrainz / Cover Art Archive
- Wikidata / Wikimedia Commons
- Deezer / VocaDB
- LRCLIB
- NetEase Cloud Music / QQ Music / KuGou (public search endpoints)

These standard HTTP/HTTPS requests expose normal network headers (such as IP address and `User-Agent`) directly to those respective services under their own privacy policies. Vesper operates no data-collection backend.

- **Update Checks & Package Downloads (Portable Edition)**: Unless "Offline Mode" is enabled or automatic update checks are turned off in Settings (or when you explicitly click "Check for Updates"), Vesper sends a read-only HTTPS GET request to the public GitHub Releases API (`https://api.github.com/repos/Casper-003/Vesper/releases/latest`) solely to read the latest stable release tag and release notes. **No device identifier, hardware fingerprint, library list, or usage telemetry is transmitted.** Update archives and their SHA-256 checksum files are downloaded from GitHub Releases only after you explicitly click "Update Now" and are verified locally before applying. Enabling "Offline Mode" blocks all automatic network lookups and update checks.

### 3. Permissions
- **Microphone**: Used solely for local real-time voice monitoring and audio mixing.
- **Files / Folders**: Used solely to read music/video directories explicitly selected by the user.
- **Internet**: Used solely for on-demand metadata/artwork/lyrics lookups, read-only GitHub Releases update checks, user-confirmed update package downloads, and user-initiated GitHub links.

### 4. Contact
For privacy or licensing questions, please open an issue at:
https://github.com/Casper-003/Vesper/issues
