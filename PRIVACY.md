# Vesper 隐私政策 / Privacy Policy

更新日期 / Last Updated: 2026-12-01

## 中文说明

Vesper 是一款面向 Windows 的开源本地家庭 KTV 软件（GNU AGPL-3.0）。我们不设账号体系，不收集任何个人身份信息，也不包含遥测、广告或行为统计 SDK。

### 1. 本机数据与媒体文件
- **本地曲库与录音/演唱**：您添加到曲库的音频、视频文件，以及麦克风实时输入仅在您的设备上本地处理，**不会上传**到 Vesper 或任何第三方服务器。
- **本机存储位置**：Vesper 仅在当前 Windows 用户的本地应用数据目录（`%LocalAppData%\Vesper\`，MSIX 打包环境下由系统映射至对应沙盒目录）保存必要运行文件：
  - `library.json`：您手动添加的曲库目录路径、歌曲元数据缓存、收藏与待播列表；
  - `shell-preferences.json`：主题、托盘驻留、音量与界面偏好；
  - `Artwork\`：本地下载的封面与艺人资料缓存；
  - `WebView2\`：全屏歌词舞台内置 WebView2 组件运行时数据。

### 2. 联网查询说明
当曲库联网补全开启或您主动搜索歌词、艺人/歌曲资料时，Vesper 会向以下公开第三方服务发送仅包含**歌名、艺人名、专辑名或时长**的查询请求，以获取元数据、封面、艺人介绍或歌词文本：
- MusicBrainz / Cover Art Archive
- Wikidata / Wikimedia Commons
- Deezer / VocaDB
- LRCLIB
- 网易云音乐 / QQ 音乐 / 酷狗（公开检索接口）

上述请求遵循标准 HTTPS/HTTP 通信机制，目标服务端可能会按其各自隐私政策接收常规网络请求信息（如 IP 地址与 `User-Agent`）。Vesper 不运营任何自有收集服务器。

### 3. 系统权限用途
- **麦克风权限**：仅用于本机实时麦克风电平检测与低延迟返听/混音。
- **文件夹/文件访问**：仅读取您主动选择添加的本地歌曲文件夹。
- **网络访问**：仅用于按需获取上述歌曲资料、封面与歌词，以及用户主动点击的 GitHub 源码外链。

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
  - `WebView2\` (runtime data for the fullscreen lyrics stage).

### 2. Network Requests
When fetching song metadata, cover art, artist profiles, or lyrics, Vesper sends search queries containing only **track titles, artist/album names, or track durations** to public third-party endpoints:
- MusicBrainz / Cover Art Archive
- Wikidata / Wikimedia Commons
- Deezer / VocaDB
- LRCLIB
- NetEase Cloud Music / QQ Music / KuGou (public search endpoints)

These standard HTTP/HTTPS requests expose normal network headers (such as IP address and `User-Agent`) directly to those respective services under their own privacy policies. Vesper operates no data-collection backend.

### 3. Permissions
- **Microphone**: Used solely for local real-time voice monitoring and audio mixing.
- **Files / Folders**: Used solely to read music/video directories explicitly selected by the user.
- **Internet**: Used solely for on-demand metadata/artwork/lyrics lookups and user-initiated GitHub links.

### 4. Contact
For privacy or licensing questions, please open an issue at:
https://github.com/Casper-003/Vesper/issues
