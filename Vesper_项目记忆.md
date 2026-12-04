# Vesper 接续摘要

更新：2026-12-04。默认只补读本摘要；模块规格按需查阅，今后演进路线与待做计划见 [开发计划](docs/开发计划.md)。

## 当前状态

- Windows 家庭 KTV，C# / .NET / WinUI 3 / MVVM / Fluent；目标打通“本地找歌 → 排队 → 全屏真好唱”。
- 已合入 `main`（`950694a`）：三层 Fluent 画布与窗口材质设置、首页 `0.382` 大横栏、非首页右侧左括号双栏（可联动与图钉固定）、9 层双态图标与系统托盘、导航/搜索/详情/曲库/多源歌词、`folia-major` 全屏歌词舞台、Phase 3.5（后台图像重构与零阻断切页）、Phase 4A（`VocalReverb` 立体声混响＋全屏右侧三选项卡抽屉与底栏自定义）及 Phase 4A+（`HowlingProtector` 零 GC 三层防啸叫、5 项可自定义全屏快捷键、`•••` 常驻入口、全站 `FluentMediaIcons` 升级，均已实机验收通过）。
- **Phase 4B + 4C（2026-12-04 已完成编码与全套自动验证，位于分支 `Casper-003/phase4bc-audio-engine`，待实机验收）**：
  - **4B 已实施＋部分真机反馈**：进程内 `FFmpeg.AutoGen 8.1.0`（BtbN LGPL 8.1.3 4 个核心 DLL，x64+ARM64）、`WasapiAudioEngine` 统一 float32 混音、**WASAPI 独占模式频道问题已实机验证解决**、MV 静音同步与自动兼容回退、MKV/MP4 多音轨/声道/同目录伴奏自动归并；**O4.3 伴奏升降调听感尚待优化，按用户指示先搁置**。
  - **4C（O4.1b）与体验修复已实施**：`Vesper.Core` 新增纯托管 `MixedRadixFft`、`MdxStftProcessor`、`LockFreeDualStereoRingBuffer`、`SeparatedCacheStore`（2 GB LRU 无损单轨 FLAC 缓存＋后台 SHA-256 校验全量迁盘）与 `ArtworkDiskCache` 上限/清理；应用层接入 `Microsoft.ML.OnnxRuntime.DirectML 1.24.4`（DXGI 独显优先＋CPU 回退＋45s 空闲释放显存）、`SeparationModelDownloader`（`hf-mirror`→`huggingface` 断点续传＋SHA-256 校验，C 盘固定模型默认 `UVR_MDXNET_KARA_2.onnx`、设置可选 `UVR-MDX-NET-Inst_HQ_4.onnx`）、`FfmpegFlacCodec`、`DualStemResampler` 与 `DecodedAudioDeck` **0 ms 三档导唱（「纯伴奏 / 弱导唱 25% / 原唱」）**、分离就绪自动淡入及 **300 ms 缓冲＋60 ms 起播预填充门控＋就绪即应用音源策略**（消除起播偶发卡顿）；全屏抽屉、歌曲详情页「伴奏」区、设置页「AI 伴奏分离与缓存」、入队后台预分离及 **Windows 10 `DesktopChildSiteBridge` 顶边/全屏 1px 白条修复**（`MainWindow.WindowChrome.cs`＋全屏拖拽区清理）均已完成。
  - **已过自动验证**：Debug/Release x64 & Release ARM64 0w/0e（x64/ARM64 `onnxruntime.dll`/`DirectML.dll` PE 与许可核对通过且未随包拷贝 Debug 层）、`Vesper.Core.Checks` **528/528**、`--monitoring-checks` **44/44**、`VESPER_CHROME_CHECK_PATH` **9/9**（Win10 `PrintWindow` 校验窗口/最大化/全屏/恢复全无白条）、`SingingCheck`（含起播预填充门控连续性）、`PlaybackCheck` **14/14**、`PreviewCheck` **11/11**、`MonitoringCheck`/`MonitoringInitCheck`、`ArtworkCheck` **Passed**、`QueueCheck` **8 轮 / 22 转场**全过。

## 从这里接续

- 当前位于分支 `Casper-003/phase4bc-audio-engine`（已推送至 `origin/Casper-003/phase4bc-audio-engine`，自 `main` `950694a` 切出）：Phase 4B + 4C 与 Win10 顶边/起播修复已提交推送，**等待 Casper 完成 4B/4C 实机听感、Win10 顶边显示、起播流畅度、AI 模型下载与 DirectML 分离速度、三档导唱切换及缓存迁移人工验收**；后续待与朋友讨论决定自动预分离策略，并择机优化 O4.3 升降调音质或合入 `main` 推进 Phase 5。
- 明确暂缓 / 搁置：O4.3 升降调音质优化（先搁置）、M06 手机点歌（首版不做）、一级导航「创作」、快速跨行高亮迟钝、整库 B 站 MV 自动爬虫。

## 规则入口

- **开发计划**：[开发计划](docs/开发计划.md)
- **功能模块**：[M01 主界面](docs/modules/M01.md)、[M02 曲库与搜索](docs/modules/M02.md)、[M03 队列](docs/modules/M03.md)、[M04 演唱](docs/modules/M04.md)、[M05 预览](docs/modules/M05.md)、[M07 歌词](docs/modules/M07.md)、[M08 音频控制](docs/modules/M08.md)
- **按需参考**：[开发与调试](docs/开发与调试.md)、[验证记录](docs/验证记录.md)（`docs/archive/` 与 `third_party/` 默认不读）
