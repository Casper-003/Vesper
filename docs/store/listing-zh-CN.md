# Vesper KTV — Microsoft Store 上架文案（zh-CN）

> 版本：`v0.2.0` · 产品名：`Vesper KTV` · Store ID：`9NMDTF6BWJFN`  
> 以下各节可直接粘贴至 Partner Center（中文 - 简体）对应字段。

---

## 1. 简短说明（Short description，上限 200 字）

```text
面向 Windows 的免费开源本地 KTV 软件。支持本地离线 AI 伴奏分离、WASAPI 低延迟耳返与混音、原生实时升降调及全屏逐字歌词界面。不上传音频，不内置曲库。
```

---

## 2. 完整产品说明（Description）

```text
Vesper KTV 是一款基于 WinUI 3 与 .NET 开发的 Windows 本地家庭 KTV 软件，免费开源，仅读取用户自有曲库。

主要功能：
• 离线 AI 伴奏分离：通过独立进程调用 DirectML GPU 在本地完成人声与伴奏分离，音频不上传。支持按需下载分离模型（含留和声模型）或手动关联本地伴奏，队列支持一键预分离，演唱中可切换纯伴奏、弱导唱、原唱及声道。
• 低延迟音频管线：统一 32-bit float 软件混音，支持 WASAPI 共享低延迟与独占模式；提供实时耳返、试麦电平、外放防啸叫保护及轻柔 / KTV / 剧场混响。
• 原生实时升降调：基于 Signalsmith Stretch，原调（0 半音）零延迟直通，支持按曲记忆调性与自动共振峰补偿。
• 全屏歌词与 MV 舞台：背景随封面主色动态变化，支持逐字/逐行高亮歌词、本地 MV 播放，以及全屏右侧调音与队列抽屉。
• 本地曲库与隐私控制：导入本地音视频文件夹后自动整理歌手、专辑与封面，支持中文拼音与首字母检索；提供彻底离线模式；商店版数据隔离于系统沙盒，卸载无残留，不改动本地音乐目录。

运行环境：
• 系统：Windows 10（1809 及以上）或 Windows 11，支持 x64 / ARM64。
• 伴奏分离：需支持 DirectX 12 / DirectML 的显卡，首次使用在「设置 > 音频与 AI 伴奏」按需下载模型。
• 音频设备：支持常见麦克风与音箱/耳机，外放开麦建议开启防啸叫保护。

声明与开源致谢：
• 本软件仅为本地播放与演唱工具，不内置、不提供也不分发任何音乐、伴奏、MV 或受版权保护的内容；商店图片仅为本地曲库界面演示。
• 开源协议：AGPL-3.0，源码仓库：https://github.com/Casper-003/Vesper
• 第三方组件：
  - 全屏歌词界面基于 folia-major（作者：chthollyphile，AGPL-3.0，https://github.com/chthollyphile/folia-major）
  - 升降调：Signalsmith Stretch / Linear（MIT）
  - 本地推理：ONNX Runtime / DirectML（MIT）
  - 解码：FFmpeg（LGPL-3.0）
  - 歌词与拼音：Lyricify.Lyrics.Helper（Apache-2.0）、ToolGood.Words（Apache-2.0）
```

---

## 3. 应用功能要点（App features，6 条）

1. `DirectML GPU 离线 AI 伴奏分离，纯伴奏 / 弱导唱 / 原唱随时切换`
2. `WASAPI 共享低延迟与独占混音，支持实时耳返与防啸叫保护`
3. `Signalsmith 原生热升降调，0 半音直通并按曲记忆调性`
4. `轻柔 / KTV / 剧场多档人声混响，全屏右侧抽屉实时调节`
5. `全屏动态封面配色歌词舞台（基于开源 folia-major），支持本地 MV`
6. `本地曲库拼音首字母检索、彻底离线模式与商店沙盒无残留卸载`

---

## 4. 搜索关键词（Search terms，7 个）

1. `KTV`
2. `点歌`
3. `伴奏分离`
4. `消原唱`
5. `本地音乐`
6. `卡拉OK`
7. `歌词`

---

## 5. 版本说明（What's new in v0.2.0）

```text
Vesper KTV v0.2.0 登陆 Microsoft Store：
• 支持 x64 / ARM64 双架构 MSIX 打包、商店增量更新与沙盒隔离卸载；
• 接入 StoreContext 应用内更新检查，提示收归左下角，不打断全屏演唱；
• 首次从便携版切换支持单向只读继承既有本地配置与索引。
```

---

## 6. 桌面截图清单（`1920×1080` PNG）

目录：[docs/store/screenshots/](screenshots/)

| 序号 | 文件 | 主题 | 说明 |
| :---: | :--- | :--- | :--- |
| 1 | `01-hero-overview.png` | 软件总览 | 主界面与队列预分离进度（封面已柔化） |
| 2 | `02-ai-separation.png` | 离线 AI 伴奏分离 | DirectML 本地分离流程与原/伴唱切换界面 |
| 3 | `03-low-latency-mixer.png` | 低延迟实时调音 | 全屏右侧调音抽屉与音频能力 |
| 4 | `04-folia-lyrics-stage.png` | 全屏歌词舞台 | 歌词界面演示（封面已替换，右下角附 `folia-major` 署名） |
| 5 | `05-local-library-search.png` | 本地曲库与搜索 | 拼音检索、离线模式与沙盒隔离（头像与封面已柔化） |
