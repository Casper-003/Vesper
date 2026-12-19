using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Vesper.Core;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.System;

namespace Vesper.App;

// Explicit isolated check: synthesized video, no personal library or preferences.
internal sealed class SingingCheckWindow : Window
{
    private readonly SingingView view = new();
    private readonly PlaybackQueue queue = new();
    private readonly List<Song> songs = [];
    private readonly SingingSession session;
    private bool started, closed, allowSeek = true, interruptPresentation, simulateSeparationWait;
    private int presentations, waitPresentations, promotedWaitCount, singOriginalClicks, retrySepClicks, seekRequests, returnRequests, exitRequests;

    internal SingingCheckWindow(string reportPath)
    {
        Content = view; Title = "Vesper · 演唱流程隔离检查";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1000, 680));
        session = new(DispatcherQueue, queue, () => songs, async () =>
        {
            presentations++;
            if (view.Visibility != Visibility.Visible) return;
            var origin = new Windows.Foundation.Rect(300, 54, 420, 150);
            var size = new Windows.Foundation.Size(view.ActualWidth, view.ActualHeight);
            view.PrepareExpansion(origin, size);
            await view.PresentFrameAsync(session!.FirstFrame);
            Task expansion = view.ExpandAsync(origin, size);
            if (interruptPresentation)
            {
                interruptPresentation = false;
                view.Visibility = Visibility.Collapsed;
                view.ResetTransition();
            }
            await expansion;
        },
        shouldWaitForSeparation: _ => simulateSeparationWait,
        promoteSeparationPriority: _ => promotedWaitCount++,
        presentWaiting: () => { waitPresentations++; return Task.CompletedTask; });
        session.Playback.Attach(view.Video);
        session.Changed += Refresh;
        queue.PropertyChanged += (_, _) => Refresh();
        view.PauseRequested += session.TogglePause;
        view.PreviousRequested += async () => await session.PreviousAsync();
        view.NextRequested += async () => await session.NextAsync();
        view.StartRequested += async () => await session.NextAsync();
        view.ReturnRequested += () => returnRequests++;
        view.ExitRequested += () => exitRequests++;
        view.SingOriginalNowRequested += () => singOriginalClicks++;
        view.RetrySeparationRequested += () => retrySepClicks++;
        view.SeekRequested += value => { seekRequests++; session.Seek(value); };
        view.Loaded += async (_, _) => { if (!started) { started = true; view.SetActive(true); await RunAsync(reportPath); } };
        Closed += (_, _) => { closed = true; session.Dispose(); view.Dispose(); };
    }

    private void Refresh()
    {
        view.UpdateState(queue.Current is not null, session.Loading, session.Ready,
            queue.State == PlaybackState.Paused, queue.Pending.Count, session.Message, allowSeek, canGoPrevious: queue.HasPrevious);
        view.UpdateTime(session.Playback.Position, session.Playback.Duration);
    }

    private async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (closed) throw new OperationCanceledException();
            if (watch.Elapsed > TimeSpan.FromSeconds(18)) throw new TimeoutException(
                $"Current={queue.Current?.SongId}, Pending={queue.Pending.Count}, Ready={session.Ready}, Loading={session.Loading}, State={session.Playback.State}, Position={session.Playback.Position}, Presentations={presentations}, Message={session.Message}");
            await Task.Delay(30);
        }
    }
    private static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private async Task RunAsync(string reportPath)
    {
        var checks = new List<object>(); string? error = null;
        void Check(bool passed, string name)
        {
            checks.Add(new { Name = name, Passed = passed });
            if (!passed) throw new InvalidOperationException(name);
        }
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;
            Directory.CreateDirectory(directory);
            StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(directory);
            StorageFile file = await folder.CreateFileAsync("singing-generated.mp4", CreationCollisionOption.ReplaceExisting);
            var composition = new MediaComposition();
            composition.Clips.Add(MediaClip.CreateFromColor(Colors.CornflowerBlue, TimeSpan.FromSeconds(30)));
            var rendered = await composition.RenderToFileAsync(file, MediaTrimmingPreference.Precise,
                MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Vga));
            composition.Clips.Clear();
            Check(rendered == TranscodeFailureReason.None, "生成无个人媒体的本地测试视频");
            songs.Add(new("singing-one", "第一首", [file.Path]));
            songs.Add(new("singing-two", "第二首", [file.Path]));
            queue.Add(songs[0]); queue.Add(songs[1]);
            interruptPresentation = true;
            await session.NextAsync();
            Check(session.Ready && !session.Loading && queue.State == PlaybackState.Playing
                && view.Visibility == Visibility.Collapsed,
                "首帧展开中返回浏览仍正常开播，不因动画停止超时而退回队首");
            view.Visibility = Visibility.Visible;
            await Until(() => session.Playback.Position > TimeSpan.FromMilliseconds(200));
            Check(session.Ready && presentations == 1 && session.FirstFrame is { PixelWidth: > 0, PixelHeight: > 0 },
                "实际解码首帧呈现后开始本地视频，队首成为当前歌曲");
            Check(queue.Current?.SongId == "singing-one" && queue.Pending.Count == 1 && queue.State == PlaybackState.Playing,
                "开始演唱只消耗队首，待播顺序保留");
            var animationOrigin = new Windows.Foundation.Rect(300, 54, 420, 150);
            var animationSize = new Windows.Foundation.Size(view.ActualWidth, view.ActualHeight);
            Task interruptedExpansion = view.ExpandAsync(animationOrigin, animationSize);
            view.ResetTransition();
            await interruptedExpansion.WaitAsync(TimeSpan.FromSeconds(1));
            Check(session.Ready && queue.Current?.SongId == "singing-one",
                "展开中返回选歌立即完成呈现等待，不误报超时或退回队首");
            Task replacedExpansion = view.ExpandAsync(animationOrigin, animationSize);
            Task latestExpansion = view.ExpandAsync(animationOrigin, animationSize);
            await replacedExpansion.WaitAsync(TimeSpan.FromSeconds(1));
            await latestExpansion.WaitAsync(TimeSpan.FromSeconds(1));
            Check(session.Ready && queue.State == PlaybackState.Playing,
                "连续展开时旧动画完成不打断新动画或当前播放");
            await view.CollapseAsync(animationOrigin, animationSize).WaitAsync(TimeSpan.FromSeconds(1));
            Check(view.Opacity == 1 && session.Ready && queue.State == PlaybackState.Playing,
                "返回浏览收起过渡动画完成后复位变换且不中断后台播放");
            var defaultPrefs = JsonSerializer.Deserialize<ShellPreferences>("{\"PaneOpen\":true}")!;
            Check(defaultPrefs.SingingSeekEnabled && defaultPrefs.LinkRightPanels && Math.Abs(defaultPrefs.RightSplitRatio - 0.382) < .001,
                "旧版偏好缺少进度与右栏设置时默认允许拖动、双栏联动且按 0.382 划分高度");
            Invoke(view.Pause);
            await Until(() => session.Playback.State == MediaPlaybackState.Paused);
            var position = session.Playback.Position;
            view.Visibility = Visibility.Collapsed; await Task.Delay(250); view.Visibility = Visibility.Visible;
            Check(queue.State == PlaybackState.Paused && (session.Playback.Position - position).Duration() < TimeSpan.FromMilliseconds(100),
                "暂停后隐藏及恢复画面不恢复播放或重置进度");
            view.SetActive(true); Refresh();
            Check(view.ControlsVisible, "暂停时操作栏保持显示");
            view.Progress.Value = 2;
            await Until(() => session.Playback.Position >= TimeSpan.FromSeconds(1.8));
            Check(queue.State == PlaybackState.Paused && seekRequests > 0, "可拖动模式定位且保留暂停状态");
            allowSeek = false; Refresh();
            int beforeSeek = seekRequests;
            view.Progress.Value = 3;
            Check(!view.Progress.IsEnabled && view.Progress.Visibility == Visibility.Collapsed && seekRequests == beforeSeek,
                "仅显示模式使用只读进度，拒绝定位操作");
            allowSeek = true; Refresh();
            Invoke(view.Pause);
            await Until(() => session.Playback.State == MediaPlaybackState.Playing);
            Check(!view.ControlsVisible, "继续演唱立即收起控制栏");
            position = session.Playback.Position;
            view.Visibility = Visibility.Collapsed;
            await Until(() => session.Playback.Position > position + TimeSpan.FromMilliseconds(250));
            view.Visibility = Visibility.Visible; view.SetActive(true);
            Check(presentations == 1 && queue.Current?.SongId == "singing-one", "返回浏览时同一播放器继续推进，不重新准备");
            await Until(() => !view.ControlsVisible);
            Check(!view.ControlsVisible, "播放中闲置三秒隐藏操作栏");
            view.Interact();
            int chromeRev = view.ChromeAnimationRevision;
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(20);
                view.Interact();
            }
            Check(view.ChromeAnimationRevision == chromeRev && view.ControlsVisible
                && view.ToolbarElement.Visibility == Visibility.Visible && view.ToolbarElement.Opacity >= 0.99,
                "控制栏淡入期间连续移动指针不重启或卡顿动画，滑入完成可正常交互");

            view.OpenDrawer(SingingDrawerTab.Tuning);
            Check(view.IsDrawerOpen && view.ActiveDrawerTab == SingingDrawerTab.Tuning && view.ControlsVisible,
                "打开全屏统一右侧抽屉调音分页并锁定控制栏显示");
            await Task.Delay(3200);
            Check(view.IsDrawerOpen && view.ControlsVisible, "右侧抽屉打开期间暂停底栏三秒自动隐藏");
            view.OpenDrawer(SingingDrawerTab.Lyrics);
            Check(view.IsDrawerOpen && view.ActiveDrawerTab == SingingDrawerTab.Lyrics,
                "全屏右侧抽屉支持切换至歌词与效果分页");
            view.SwitchDrawerTab(SingingDrawerTab.Settings);
            Check(view.IsDrawerOpen && view.ActiveDrawerTab == SingingDrawerTab.Settings,
                "设置已独立成为抽屉并列选项卡并可平滑切入");
            view.SwitchDrawerTab(SingingDrawerTab.Lyrics);
            Check(view.IsDrawerOpen && view.ActiveDrawerTab == SingingDrawerTab.Lyrics,
                "从设置选项卡切回原抽屉分页");
            view.ApplyToolbarShortcuts(new SingingToolbarShortcuts(ShowAccompaniment: true, ShowKeyShift: false, ShowLyrics: true, ShowMixer: true, ShowReverb: false));
            Check(view.AccompanimentShortcutButton.Visibility == Visibility.Visible
                && view.KeyShiftShortcutButton.Visibility == Visibility.Collapsed
                && view.LyricsButton.Visibility == Visibility.Visible
                && view.MixerButton.Visibility == Visibility.Visible
                && view.ReverbShortcutButton.Visibility == Visibility.Collapsed
                && view.DrawerOverflowButton.Visibility == Visibility.Visible,
                "默认底栏下原/伴唱、歌词、调音与常驻「•••」面板入口并排显示，升降调与混响默认隐藏");
            view.ApplyToolbarShortcuts(new SingingToolbarShortcuts(ShowAccompaniment: true, ShowKeyShift: true, ShowLyrics: true, ShowMixer: true, ShowReverb: true));
            Check(view.AccompanimentShortcutButton.Visibility == Visibility.Visible
                && view.KeyShiftShortcutButton.Visibility == Visibility.Visible
                && view.LyricsButton.Visibility == Visibility.Visible
                && view.MixerButton.Visibility == Visibility.Visible
                && view.ReverbShortcutButton.Visibility == Visibility.Visible
                && view.DrawerOverflowButton.Visibility == Visibility.Visible,
                "新增快捷按钮在现有布局基础上并排显示，不占用「•••」图标");
            view.ApplyToolbarShortcuts(new SingingToolbarShortcuts(ShowAccompaniment: false, ShowKeyShift: false, ShowLyrics: false, ShowMixer: false, ShowReverb: true));
            Check(view.AccompanimentShortcutButton.Visibility == Visibility.Collapsed
                && view.KeyShiftShortcutButton.Visibility == Visibility.Collapsed
                && view.LyricsButton.Visibility == Visibility.Collapsed
                && view.MixerButton.Visibility == Visibility.Collapsed
                && view.ReverbShortcutButton.Visibility == Visibility.Visible
                && view.DrawerOverflowButton.Visibility == Visibility.Visible,
                "隐藏部分快捷按钮时仅显已选快捷按钮与常驻「•••」面板入口");
            view.ApplyToolbarShortcuts(new SingingToolbarShortcuts(ShowAccompaniment: true, ShowKeyShift: false, ShowLyrics: true, ShowMixer: true, ShowReverb: false));

            Check(view.TuningCardTitles.SequenceEqual(new[] { "原 / 伴唱", "伴奏升降调", "音量", "耳返与防护", "人声混响" }),
                "调音分页按高频顺序排列：原/伴唱 → 伴奏升降调 → 音量 → 耳返与防护 → 人声混响");

            var keyChanges = new List<int>();
            bool? rememberedVal = null;
            view.KeyShiftChanged += v => keyChanges.Add(v);
            view.RememberKeyShiftChanged += v => rememberedVal = v;
            view.UpdateAudioState(new SingingAudioSnapshot(
                SongId: "s1", HasSong: true, ReadOnly: false,
                AccompanimentMode: AccompanimentMode.Accompaniment, ActiveSourceKind: AccompanimentSourceKind.ManualLocal,
                HasExternalInstrumental: true, ExternalInstrumentalName: "demo_inst.flac", ExternalIsManual: true,
                Tracks: [], ActiveTrackIndex: -1, ChannelMode: StereoChannelMode.Stereo,
                KeyShiftSemitones: 2, RememberKeyShift: false,
                IsUsingCompatibilityFallback: false, FallbackReason: ""));
            Check(view.KeyShiftValueReadout.Text == "+2 半音" && !view.IsCompatibilityFallbackBannerVisible,
                "调音抽屉正确显示当前升降调读数且正常解码不显兼容回退提示");
            Invoke(view.KeyShiftPlusButton);
            Invoke(view.KeyShiftMinusButton);
            Invoke(view.KeyShiftResetButton);
            view.RememberKeyShiftToggle.IsOn = true;
            Check(keyChanges.SequenceEqual(new[] { 3, 1, 0 }) && rememberedVal == true,
                "升降调 +1/-1/点击归零 与记住本曲音调开关事件触发准确");

            view.UpdateAudioState(new SingingAudioSnapshot(
                SongId: "s1", HasSong: true, ReadOnly: false,
                AccompanimentMode: AccompanimentMode.Original, ActiveSourceKind: AccompanimentSourceKind.Auto,
                HasExternalInstrumental: false, ExternalInstrumentalName: null, ExternalIsManual: false,
                Tracks: [], ActiveTrackIndex: -1, ChannelMode: StereoChannelMode.Stereo,
                KeyShiftSemitones: 0, RememberKeyShift: false,
                IsUsingCompatibilityFallback: true, FallbackReason: "当前文件使用系统兼容解码，暂不支持升降调与独占混音"));
            Check(view.IsCompatibilityFallbackBannerVisible && !view.KeyShiftPlusButton.IsEnabled && !view.KeyShiftMinusButton.IsEnabled,
                "兼容回退模式下显示轻提示并锁定升降调按钮");

            Check(Vesper.App.Audio.FfmpegRuntime.IsAvailable, "内置 FFmpeg LGPL 解码运行时已随包就绪");
            string wavPath = Path.Combine(directory, "ffmpeg-probe.wav");
            await WriteSyntheticStereoWavAsync(wavPath, 44100, 4410);
            using (var decoder = new Vesper.App.Audio.FfmpegAudioDecoder(wavPath))
            {
                decoder.OpenTrack(decoder.Tracks[0].StreamIndex, 48000);
                var pcm = new float[2048 * 2];
                int readFrames = decoder.ReadStereoFrames(pcm);
                Check(decoder.Tracks.Count == 1 && !decoder.HasVideo && readFrames > 0,
                    "内置 FFmpeg 解码器可正常探测音轨、忽略伪视频并重采样输出立体声 float32");
            }

            string fakeHlsPath = Path.Combine(directory, "fake-hls.m3u8");
            await File.WriteAllTextAsync(fakeHlsPath,
                "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\nhttp://127.0.0.1:1/seg.ts\n#EXT-X-ENDLIST\n");
            bool hlsBlocked = false;
            try
            {
                using var blockedDecoder = new Vesper.App.Audio.FfmpegAudioDecoder(fakeHlsPath);
            }
            catch (InvalidOperationException)
            {
                hlsBlocked = true;
            }
            Check(hlsBlocked, "FFmpeg 解码器通过 protocol_whitelist=file 拦截包含网络段的伪 HLS 播放列表");

            // 4C FLAC round-trip & zero priming shift check
            int flacFrames = 44100;
            float[] origFlacL = new float[flacFrames];
            float[] origFlacR = new float[flacFrames];
            for (int i = 0; i < flacFrames; i++)
            {
                origFlacL[i] = MathF.Sin(2f * MathF.PI * 440f * i / 44100f) * 0.5f;
                origFlacR[i] = MathF.Cos(2f * MathF.PI * 330f * i / 44100f) * 0.4f;
            }
            string roundTripFlacPath = Path.Combine(directory, "roundtrip.flac");
            Vesper.App.Audio.FfmpegFlacCodec.EncodeStereoFlac16Bit(roundTripFlacPath, origFlacL, origFlacR, 44100);
            var (decFlacL, decFlacR) = Vesper.App.Audio.FfmpegFlacCodec.DecodeAllTo44k1StereoFloat32(roundTripFlacPath);
            float maxFlacErr = 0f;
            int minFlacLen = Math.Min(flacFrames, decFlacL.Length);
            for (int i = 0; i < minFlacLen; i++)
            {
                maxFlacErr = MathF.Max(maxFlacErr, MathF.Abs(decFlacL[i] - origFlacL[i]));
                maxFlacErr = MathF.Max(maxFlacErr, MathF.Abs(decFlacR[i] - origFlacR[i]));
            }
            Check(decFlacL.Length == flacFrames && maxFlacErr < 1e-4f,
                $"内置 FFmpeg 16-bit FLAC 编码/解码往返帧数严格一致且误差 {maxFlacErr:E2} < 1e-4");

            string? durationCapMessage = null;
            try
            {
                Vesper.App.Audio.FfmpegFlacCodec.DecodeAllTo44k1StereoFloat32(
                    roundTripFlacPath,
                    maxDuration: TimeSpan.FromMilliseconds(500));
            }
            catch (InvalidOperationException ex)
            {
                durationCapMessage = ex.Message;
            }
            Check(!string.IsNullOrWhiteSpace(durationCapMessage) && durationCapMessage.Contains("上限", StringComparison.Ordinal),
                "FfmpegFlacCodec 超出分离时长上限时明确拒绝并提示上限");

            // 4C Dual-stem 0 ms blend & SeekExact check
            string primary48kWav = Path.Combine(directory, "primary-48k.wav");
            await WriteSyntheticStereoWavAsync(primary48kWav, 48000, 48000 * 2, amplitude: 16384);
            string silentFlacPath = Path.Combine(directory, "silent-inst.flac");
            Vesper.App.Audio.FfmpegFlacCodec.EncodeStereoFlac16Bit(silentFlacPath, new float[44100 * 2], new float[44100 * 2], 44100);

            using (var seekProbe = new Vesper.App.Audio.FfmpegAudioDecoder(primary48kWav))
            {
                seekProbe.OpenTrack(seekProbe.Tracks[0].StreamIndex, 48000);
                seekProbe.SeekExact(0.5);
                var seekPcm = new float[256 * 2];
                int sr = seekProbe.ReadStereoFrames(seekPcm);
                float expectedZero = MathF.Sin(2f * MathF.PI * 440f * 0.5f) * 0.5f;
                Check(sr > 0 && MathF.Abs(seekPcm[0] - expectedZero) < 0.02f,
                    "FfmpegAudioDecoder.SeekExact 实现精确采样级定位对齐");
            }

            using (var blendDeck = new Vesper.App.Audio.DecodedAudioDeck(DispatcherQueue, primary48kWav, 48000, enablePitchShift: false))
            {
                blendDeck.Start();
                blendDeck.SetAudioConfiguration(
                    newAccompanimentMode: AccompanimentMode.Original,
                    newExternalPath: silentFlacPath,
                    updateExternalPath: true,
                    isAiSyncedBlend: true);
                blendDeck.Play();

                var readBuf = new float[512 * 2];
                float PeakOf(float[] buf) => buf.Max(MathF.Abs);
                float peakOrig = 0f;
                for (int tries = 0; tries < 25; tries++)
                {
                    await Task.Delay(25);
                    blendDeck.ReadMixedFrames(readBuf, 1.0f);
                    peakOrig = MathF.Max(peakOrig, PeakOf(readBuf));
                    if (peakOrig > 0.42f) break;
                }

                blendDeck.SetAudioConfiguration(
                    newAccompanimentMode: AccompanimentMode.GuideVocal25,
                    newExternalPath: silentFlacPath,
                    updateExternalPath: true,
                    isAiSyncedBlend: true);
                await Task.Delay(35);
                var rampBuf = new float[2048 * 2];
                blendDeck.ReadMixedFrames(rampBuf, 1.0f);
                await Task.Delay(35);
                blendDeck.ReadMixedFrames(readBuf, 1.0f);
                float peakGuide25 = PeakOf(readBuf);

                blendDeck.SetAudioConfiguration(
                    newAccompanimentMode: AccompanimentMode.Accompaniment,
                    newExternalPath: silentFlacPath,
                    updateExternalPath: true,
                    isAiSyncedBlend: true);
                await Task.Delay(35);
                blendDeck.ReadMixedFrames(rampBuf, 1.0f);
                await Task.Delay(35);
                blendDeck.ReadMixedFrames(readBuf, 1.0f);
                float peakInstOnly = PeakOf(readBuf);

                Check(peakOrig > 0.42f && peakGuide25 is > 0.09f and < 0.16f && peakInstOnly < 0.005f,
                    $"DecodedAudioDeck 双轨 0ms 导唱混合幅度准确 (原唱={peakOrig:F2}, 弱导唱25%={peakGuide25:F2}, 纯伴奏={peakInstOnly:F3})");
            }

            // 4B/4C Startup prefill continuity check (prevents initial stutter on track switch + immediate Play)
            using (var startupDeck = new Vesper.App.Audio.DecodedAudioDeck(DispatcherQueue, primary48kWav, 48000, enablePitchShift: false))
            {
                startupDeck.Start();
                startupDeck.SetAudioConfiguration(
                    newAccompanimentMode: AccompanimentMode.Original,
                    newExternalPath: silentFlacPath,
                    updateExternalPath: true,
                    isAiSyncedBlend: true);
                startupDeck.Play();

                var callbackBuf = new float[480 * 2]; // 10 ms @ 48 kHz
                bool sawAudible = false;
                bool clockHeldDuringPrefill = true;
                bool monotonicPos = true;
                int audibleCallbacks = 0;
                int stutterUnderruns = 0;
                TimeSpan lastPos = TimeSpan.Zero;

                for (int step = 0; step < 45 && audibleCallbacks < 14; step++)
                {
                    await Task.Delay(10);
                    startupDeck.ReadMixedFrames(callbackBuf, 1.0f);
                    float peak = callbackBuf.Max(MathF.Abs);
                    TimeSpan pos = startupDeck.Position;

                    if (!sawAudible)
                    {
                        if (peak > 0.01f)
                        {
                            sawAudible = true;
                            audibleCallbacks = 1;
                            lastPos = pos;
                        }
                        else if (pos.TotalSeconds > 0.001)
                        {
                            clockHeldDuringPrefill = false;
                        }
                    }
                    else
                    {
                        audibleCallbacks++;
                        if (peak < 0.05f) stutterUnderruns++;
                        if (pos <= lastPos) monotonicPos = false;
                        lastPos = pos;
                    }
                }

                Check(sawAudible && audibleCallbacks >= 10 && stutterUnderruns == 0 && clockHeldDuringPrefill && monotonicPos,
                    $"起播预填充门控连续无断帧 (连续回调={audibleCallbacks}, 断帧={stutterUnderruns}, 预填充时钟静止={clockHeldDuringPrefill}, 时钟单调={monotonicPos})");
            }

            // C1 Hot pitch-shift continuity check (single-source 0->+2->+4->0 and AI dual-stem 0->-2->Guide25->Inst->0)
            using (var pitchDeck = new Vesper.App.Audio.DecodedAudioDeck(DispatcherQueue, primary48kWav, 48000, enablePitchShift: true))
            {
                pitchDeck.Start();
                pitchDeck.Play();

                var cbBuf = new float[480 * 2]; // 10 ms @ 48 kHz
                bool started = false;
                bool monotonic = true;
                int dropouts = 0;
                TimeSpan lastPos = TimeSpan.Zero;

                for (int step = 0; step < 80; step++)
                {
                    if (step == 15) pitchDeck.SetKeyShift(2);
                    else if (step == 35) pitchDeck.SetKeyShift(4);
                    else if (step == 55) pitchDeck.SetKeyShift(0);

                    await Task.Delay(10);
                    pitchDeck.ReadMixedFrames(cbBuf, 1.0f);
                    float peak = cbBuf.Max(MathF.Abs);
                    TimeSpan pos = pitchDeck.Position;

                    if (!started)
                    {
                        if (peak > 0.05f) { started = true; lastPos = pos; }
                    }
                    else
                    {
                        if (peak < 0.01f) dropouts++;
                        if (pos < lastPos) monotonic = false;
                        lastPos = pos;
                    }
                }

                Check(started && dropouts == 0 && monotonic && pitchDeck.KeyShiftSemitones == 0,
                    $"DecodedAudioDeck 热移调连续性（单轨 0→+2→+4→0）无断音无跳表 (断帧={dropouts}, 时钟单调={monotonic})");
            }

            using (var aiPitchDeck = new Vesper.App.Audio.DecodedAudioDeck(DispatcherQueue, primary48kWav, 48000, enablePitchShift: true))
            {
                aiPitchDeck.Start();
                aiPitchDeck.SetAudioConfiguration(
                    newAccompanimentMode: AccompanimentMode.Original,
                    newExternalPath: silentFlacPath,
                    updateExternalPath: true,
                    isAiSyncedBlend: true);
                aiPitchDeck.Play();

                var cbBuf = new float[480 * 2];
                bool started = false;
                bool monotonic = true;
                int dropouts = 0;
                TimeSpan lastPos = TimeSpan.Zero;

                for (int step = 0; step < 90; step++)
                {
                    if (step == 15) aiPitchDeck.SetKeyShift(-2);
                    else if (step == 35) aiPitchDeck.SetAudioConfiguration(newAccompanimentMode: AccompanimentMode.GuideVocal25, newExternalPath: silentFlacPath, updateExternalPath: true, isAiSyncedBlend: true);
                    else if (step == 55) aiPitchDeck.SetAudioConfiguration(newAccompanimentMode: AccompanimentMode.Accompaniment, newExternalPath: silentFlacPath, updateExternalPath: true, isAiSyncedBlend: true);
                    else if (step == 70) aiPitchDeck.SetKeyShift(0);

                    await Task.Delay(10);
                    aiPitchDeck.ReadMixedFrames(cbBuf, 1.0f);
                    float peak = cbBuf.Max(MathF.Abs);
                    TimeSpan pos = aiPitchDeck.Position;

                    if (!started)
                    {
                        if (peak > 0.05f) { started = true; lastPos = pos; }
                    }
                    else
                    {
                        if (step < 55 && peak < 0.005f) dropouts++;
                        if (pos < lastPos) monotonic = false;
                        lastPos = pos;
                    }
                }

                Check(started && dropouts == 0 && monotonic && aiPitchDeck.KeyShiftSemitones == 0,
                    $"DecodedAudioDeck AI 双轨热移调与共振峰自动切换（0→-2→弱导唱→纯伴奏→0）无断音无跳表 (断帧={dropouts}, 时钟单调={monotonic})");
            }

            // 4C DXGI GPU adapter detection
            var gpuChoice = Vesper.App.Audio.DxgiGpuSelector.DetectPreferredAdapter();
            Check(!string.IsNullOrWhiteSpace(gpuChoice.Description),
                $"DXGI 图形适配器探测正常完成（{gpuChoice.Description}）");

            await RunSeparationDownloaderChecksAsync(directory, Check);

            // 4C Drawer UI checks: 2-tier vs 3-tier, download confirm, progress/cancel, regenerate
            var acompModes = new List<AccompanimentMode>();
            var genRequests = new List<bool>();
            int cancelRequests = 0;
            view.AccompanimentModeChanged += m => acompModes.Add(m);
            view.GenerateAiAccompanimentRequested += regen => genRequests.Add(regen);
            view.CancelAiAccompanimentRequested += () => cancelRequests++;

            view.UpdateAudioState(new SingingAudioSnapshot(
                SongId: "s4c", HasSong: true, ReadOnly: false,
                AccompanimentMode: AccompanimentMode.Original, ActiveSourceKind: AccompanimentSourceKind.Auto,
                HasExternalInstrumental: false, ExternalInstrumentalName: null, ExternalIsManual: false,
                Tracks: [], ActiveTrackIndex: -1, ChannelMode: StereoChannelMode.Stereo,
                KeyShiftSemitones: 0, RememberKeyShift: false,
                IsUsingCompatibilityFallback: false, FallbackReason: "",
                SupportsThreeTierGuide: false, HasAiCache: false, AiCachedModelId: null, AiCacheMatchesSelectedModel: false,
                SelectedModelId: "kara_2", SelectedModelShortLabel: "KTV 留和声 (KARA_2)", SelectedModelSizeMb: 50.3,
                IsSelectedModelDownloaded: false, ActiveSeparationJob: null));
            Check(view.AccompanimentGuideButton.Visibility == Visibility.Collapsed
                && view.InlineDownloadConfirmPanel.Visibility == Visibility.Collapsed,
                "未生成 AI 伴奏时默认两档原/伴唱布局且折叠下载确认条");

            Invoke(view.GenerateAiButton);
            Check(view.InlineDownloadConfirmPanel.Visibility == Visibility.Visible && genRequests.Count == 0,
                "本地缺少模型时点击一键生成先内联确认下载");
            Invoke(view.ConfirmDownloadAiButton);
            Check(genRequests.SequenceEqual(new[] { false }) && view.InlineDownloadConfirmPanel.Visibility == Visibility.Collapsed,
                "确认下载后派发首次分离请求并收起确认条");

            view.UpdateAudioState(new SingingAudioSnapshot(
                SongId: "s4c", HasSong: true, ReadOnly: false,
                AccompanimentMode: AccompanimentMode.Original, ActiveSourceKind: AccompanimentSourceKind.Auto,
                HasExternalInstrumental: false, ExternalInstrumentalName: null, ExternalIsManual: false,
                Tracks: [], ActiveTrackIndex: -1, ChannelMode: StereoChannelMode.Stereo,
                KeyShiftSemitones: 0, RememberKeyShift: false,
                IsUsingCompatibilityFallback: false, FallbackReason: "",
                SupportsThreeTierGuide: false, HasAiCache: false, AiCachedModelId: null, AiCacheMatchesSelectedModel: false,
                SelectedModelId: "kara_2", SelectedModelShortLabel: "KTV 留和声 (KARA_2)", SelectedModelSizeMb: 50.3,
                IsSelectedModelDownloaded: true,
                ActiveSeparationJob: new SeparationJobProgress("s4c", "测试曲", "kara_2", SeparationJobStage.Separating, 0.56, "AI 分离中 (5/10)")));
            Check(Math.Abs(view.AiProgressBar.Value - 56.0) < 0.5, "分离进度条实时映射作业进度");
            Invoke(view.CancelAiButton);
            Check(cancelRequests == 1, "分离期间可随时点击取消按钮中止作业");

            view.UpdateAudioState(new SingingAudioSnapshot(
                SongId: "s4c", HasSong: true, ReadOnly: false,
                AccompanimentMode: AccompanimentMode.GuideVocal25, ActiveSourceKind: AccompanimentSourceKind.AiCache,
                HasExternalInstrumental: false, ExternalInstrumentalName: null, ExternalIsManual: false,
                Tracks: [], ActiveTrackIndex: -1, ChannelMode: StereoChannelMode.Stereo,
                KeyShiftSemitones: 0, RememberKeyShift: false,
                IsUsingCompatibilityFallback: false, FallbackReason: "",
                SupportsThreeTierGuide: true, HasAiCache: true, AiCachedModelId: "kara_2", AiCacheMatchesSelectedModel: false,
                SelectedModelId: "inst_hq_4", SelectedModelShortLabel: "纯净伴奏 (Inst_HQ_4)", SelectedModelSizeMb: 56.3,
                IsSelectedModelDownloaded: true, ActiveSeparationJob: null));
            Check(view.AccompanimentGuideButton.Visibility == Visibility.Visible
                && view.RegenerateAiButton.Visibility == Visibility.Visible,
                "AI 伴奏缓存展开三档「纯伴奏/弱导唱25%/原唱」且切换模型保留旧缓存并显重新生成");
            Invoke(view.AccompanimentGuideButton);
            Invoke(view.RegenerateAiButton);
            Check(acompModes.Contains(AccompanimentMode.GuideVocal25) && genRequests.LastOrDefault() == true,
                "三档弱导唱按钮与用当前模型重新生成按钮事件触发正确");

            using (var monitoring = new MonitoringPanel(new ShellPreferences(), () => false))
            {
                view.BindMonitoring(monitoring);
                Check(!monitoring.HowlingProtectionEnabled && !view.HowlingToggle.IsOn,
                    "全屏抽屉调音分页防啸叫开关默认关闭");
                monitoring.HowlingProtectionEnabled = true;
                Check(view.HowlingToggle.IsOn,
                    "控制器开启防啸叫后抽屉内开关实时同步开启");
                view.HowlingToggle.IsOn = false;
                Check(!monitoring.HowlingProtectionEnabled,
                    "抽屉内关闭防啸叫开关实时回写控制器状态");
                view.UnbindMonitoring();
            }

            view.CloseDrawer(immediate: true);
            Check(!view.IsDrawerOpen, "关闭右侧抽屉后恢复舞台交互");

            session.TogglePause();
            await Until(() => session.Playback.State == MediaPlaybackState.Paused);
            Check(queue.Current?.SongId == "singing-one", "手动切歌检查前锁定当前歌曲，隔离自然结束");
            Invoke(view.Next);
            await Until(() => queue.Current?.SongId == "singing-two" && session.Ready && !session.Loading);
            Check(queue.Pending.Count == 0 && presentations == 2, "切歌按钮进入待播下一首");
            Invoke(view.Previous);
            await Until(() => queue.Current?.SongId == "singing-one" && session.Ready && !session.Loading);
            Check(queue.Pending.Count == 1 && queue.Pending[0].SongId == "singing-two" && presentations == 3,
                "底栏「上一首」按钮切回上一首并将当前歌退回待播队首");
            Invoke(view.Next);
            await Until(() => queue.Current?.SongId == "singing-two" && session.Ready && !session.Loading);
            queue.Add(songs[0]); view.Visibility = Visibility.Collapsed;
            session.Seek(session.Playback.Duration - TimeSpan.FromMilliseconds(250));
            await Until(() => queue.Current?.SongId == "singing-one" && session.Ready && !session.Loading);
            Check(view.Visibility == Visibility.Collapsed && presentations == 5, "浏览期间自然结束自动下一首，不主动显示演唱画面");
            view.Visibility = Visibility.Visible;
            session.Seek(session.Playback.Duration - TimeSpan.FromMilliseconds(250));
            await Until(() => queue.Current is null && !session.Ready);
            Check(queue.State == PlaybackState.Idle && queue.Pending.Count == 0, "自然结束且无待播进入等待");
            queue.Add(songs[0]); await Task.Delay(100);
            Check(queue.Current is null && !session.Ready, "等待时新增歌曲不自动开始");
            await session.NextAsync();
            await session.NextAsync();
            Check(queue.Current is null && queue.Pending.Count == 0 && !session.Ready, "无待播时切歌结束当前歌曲并等待");
            queue.Add(songs[0]); queue.Add(songs[1]);
            await session.NextAsync(); session.Exit();
            Check(queue.Current is null && queue.Pending.Select(item => item.SongId).SequenceEqual(new[] { "singing-one", "singing-two" })
                && session.Playback.State == MediaPlaybackState.None, "退出本场释放播放，当前歌曲回队首且保留待播顺序");
            await session.NextAsync();
            Check(session.Playback.Position < TimeSpan.FromSeconds(1), "退出后再次开始从头播放");
            session.Exit();
            Task preparing = session.NextAsync(); session.Exit(); await preparing;
            Check(queue.Current is null && !session.Ready && !session.Loading && queue.Pending.Count == 2,
                "准备期间退出，晚到结果不能复活播放或消耗队列");

            // Keyboard shortcut & previous-song flow checks
            Check(SingingKeyBindings.Defaults.ExitKey == VirtualKey.Escape
                && SingingKeyBindings.Defaults.ReturnKey == VirtualKey.Back
                && SingingKeyBindings.Defaults.PreviousKey == VirtualKey.PageUp
                && SingingKeyBindings.Defaults.NextKey == VirtualKey.PageDown
                && SingingKeyBindings.Defaults.PauseKey == VirtualKey.Space
                && !SingingKeyBindings.IsBindable(VirtualKey.LeftShift),
                "默认演唱快捷键为 Esc/Backspace/PgUp/PgDn/Space 且拒绝单独修饰键");
            SingingKeyBindings swapped = SingingKeyBindings.Defaults.WithKey(SingingShortcutAction.TogglePause, VirtualKey.PageDown);
            Check(swapped.PauseKey == VirtualKey.PageDown && swapped.NextKey == VirtualKey.Space,
                "自定义快捷键改绑冲突按键时自动互换，不产生空绑或重复绑定");

            await session.NextAsync();
            await Until(() => queue.Current?.SongId == "singing-one" && session.Ready && !session.Loading);
            view.SetActive(true);
            Check(view.HandleShortcutKeyForTest(VirtualKey.Space), "Space 快捷键触发暂停");
            await Until(() => session.Playback.State == MediaPlaybackState.Paused);
            Check(view.HandleShortcutKeyForTest(VirtualKey.Space), "Space 快捷键恢复播放");
            await Until(() => session.Playback.State == MediaPlaybackState.Playing);
            Check(view.HandleShortcutKeyForTest(VirtualKey.PageDown), "PgDn 快捷键切至下一首");
            await Until(() => queue.Current?.SongId == "singing-two" && session.Ready && !session.Loading);
            Check(view.HandleShortcutKeyForTest(VirtualKey.PageUp), "PgUp 快捷键切回上一首");
            await Until(() => queue.Current?.SongId == "singing-one" && session.Ready && !session.Loading);
            Check(queue.Pending.Count == 1 && queue.Pending[0].SongId == "singing-two",
                "PgUp 切回上一首后原曲目保留在待播队首");

            int returnsBefore = returnRequests;
            Check(view.HandleShortcutKeyForTest(VirtualKey.Back) && returnRequests == returnsBefore + 1,
                "Backspace 快捷键触发暂时退出找歌");

            view.OpenDrawer(SingingDrawerTab.Settings);
            int exitsBefore = exitRequests;
            Check(view.HandleShortcutKeyForTest(VirtualKey.Escape) && !view.IsDrawerOpen && exitRequests == exitsBefore,
                "抽屉打开时按 Esc 优先收起抽屉，不直接退场");
            Check(view.HandleShortcutKeyForTest(VirtualKey.Escape) && exitRequests == exitsBefore + 1,
                "抽屉关闭时按 Esc 触发退出演唱（带确认弹窗入口）");

            view.ApplyKeyBindings(SingingKeyBindings.Defaults.WithKey(SingingShortcutAction.TogglePause, VirtualKey.P));
            Check(view.HandleShortcutKeyForTest(VirtualKey.P), "自定义绑定按键 P 正常触发暂停");
            await Until(() => session.Playback.State == MediaPlaybackState.Paused);
            view.ApplyKeyBindings(SingingKeyBindings.Defaults);
            session.Exit();
            queue.Pending.Clear();
            queue.Add(new("missing", "已移除文件", [file.Path + ".missing"]));
            await session.NextAsync();
            Check(queue.Current is null && queue.Pending.Count == 1 && session.Message.Contains("没有可播放"), "不可用队首跳过并保留待播项，全部不可用时清楚提示");
            queue.Pending.Clear();
            string invalidPath = Path.Combine(directory, "invalid-singing.mp4");
            await File.WriteAllTextAsync(invalidPath, "not media");
            songs.Add(new("singing-invalid", "损坏视频", [invalidPath])); queue.Add(songs[^1]);
            await session.NextAsync();
            Check(!session.Ready && queue.Current is null && queue.Pending.Count == 1 && session.Message.Length > 0,
                "损坏媒体失败后保留队首并提供错误提示");

            // A3: Fullscreen separation waiting screen & session lifecycle checks
            view.CloseDrawer(immediate: true);
            queue.Pending.Clear();
            queue.Add(songs[0]);
            simulateSeparationWait = true;
            await session.NextAsync();
            Check(session.WaitingForSeparation && session.SeparationWaitStatus == SeparationWaitStatus.Waiting
                && !session.Ready && !session.Loading && promotedWaitCount == 1 && waitPresentations == 1,
                "A3: 正在分离/排队曲目开唱时直接进入分离等待态并触发插队优先与全屏呈现");

            var waitJob = new SeparationJobProgress(songs[0].Id, songs[0].Title, "kara_2", SeparationJobStage.Separating, 0.56, "AI 分离中 (14/25) · DirectML", false);
            view.UpdateSeparationWaitPresentation(
                SingingSeparationWaitPolicy.BuildPresentation(SeparationWaitStatus.Waiting, songs[0].Id, songs[0].Title, "测试艺人", "KTV 留和声 (KARA_2)", waitJob),
                coverImage: null,
                dominantArgb: 0xFF39C5BB,
                readOnly: false,
                windowIsActive: true);
            Refresh();
            Check(view.IsSeparationWaitActive && view.ControlsVisible && !view.Pause.IsEnabled && view.Next.IsEnabled
                && view.SeparationWaitSingOriginalButton.Visibility == Visibility.Visible
                && view.SeparationWaitRetryButton.Visibility == Visibility.Collapsed,
                "A3: 全屏分离等待态锁定底栏显示、禁用暂停、保留切歌与轻量直接唱原唱按钮");

            Invoke(view.SeparationWaitSingOriginalButton);
            Check(singOriginalClicks == 1, "A3: 点击直接唱原唱按钮正确派发逃生口事件");

            session.MarkSeparationWaitFailed(songs[0].Id, "模拟 GPU 推理失败");
            view.UpdateSeparationWaitPresentation(
                SingingSeparationWaitPolicy.BuildPresentation(SeparationWaitStatus.Failed, songs[0].Id, songs[0].Title, "测试艺人", "KTV 留和声 (KARA_2)", null, session.SeparationWaitError),
                coverImage: null,
                dominantArgb: 0xFF39C5BB,
                readOnly: false,
                windowIsActive: true);
            Refresh();
            Check(session.SeparationWaitStatus == SeparationWaitStatus.Failed
                && view.SeparationWaitSingOriginalButton.Visibility == Visibility.Visible
                && view.SeparationWaitRetryButton.Visibility == Visibility.Visible,
                "A3: 分离失败态清晰展示直接唱原唱与重试分离按钮且不卡死");

            Invoke(view.SeparationWaitRetryButton);
            Check(retrySepClicks == 1 && session.RetrySeparationWait(songs[0].Id) && session.SeparationWaitStatus == SeparationWaitStatus.Waiting,
                "A3: 重试分离按钮触发事件并将等待会话恢复为分离等待态");

            Check(session.MarkSeparationWaitReadyWhileBrowsing(songs[0].Id) && session.SeparationWaitStatus == SeparationWaitStatus.ReadyWhileBrowsing,
                "A3: 暂退浏览期间分离完成转为就绪待确认态不擅自自动开唱");

            simulateSeparationWait = false;
            await session.ResumeFromSeparationWaitAsync(keepStartingOverlay: true);
            Check(session.Ready && !session.WaitingForSeparation && queue.State == PlaybackState.Playing,
                "A3: 从分离等待就绪态恢复后无缝进入播放并清除等待覆盖层");
            view.UpdateSeparationWaitPresentation(
                SingingSeparationWaitPolicy.BuildPresentation(SeparationWaitStatus.None, "", "", "", "", null),
                coverImage: null, dominantArgb: null, readOnly: false, windowIsActive: true);
            session.Exit();
            Refresh();
            Check(view.WaitingExitButton.Visibility == Visibility.Visible && view.Start.Visibility == Visibility.Visible,
                "等待画面有待播时同时显示开始演唱与退出本场按钮");
            queue.Pending.Clear();
            Refresh();
            int exitsBeforeWaitingClick = exitRequests;
            Check(view.WaitingExitButton.Visibility == Visibility.Visible && view.Start.Visibility == Visibility.Collapsed,
                "演唱结束无待播时在等待画面居中显示退出本场按钮");
            Invoke(view.WaitingExitButton);
            Check(exitRequests == exitsBeforeWaitingClick + 1, "点击等待画面退出本场按钮正确触发退出本场");
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally
        {
            session.Dispose();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
            {
                Passed = error is null, Checks = checks, Error = error,
                Limits = "隔离验证会话、原生媒体及控件事件；整窗全屏往返、真实文件听感、磨砂玻璃和展开观感须用户人工验收。"
            }, new JsonSerializerOptions { WriteIndented = true }));
            if (!closed) Close();
        }
    }

    private static async Task WriteSyntheticStereoWavAsync(string path, int sampleRate, int frames, short amplitude = 8000)
    {
        int dataBytes = frames * 4;
        var buffer = new byte[44 + dataBytes];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(buffer, 0);
        BitConverter.GetBytes(36 + dataBytes).CopyTo(buffer, 4);
        System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(buffer, 8);
        BitConverter.GetBytes(16).CopyTo(buffer, 16);
        BitConverter.GetBytes((short)1).CopyTo(buffer, 20);
        BitConverter.GetBytes((short)2).CopyTo(buffer, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(buffer, 24);
        BitConverter.GetBytes(sampleRate * 4).CopyTo(buffer, 28);
        BitConverter.GetBytes((short)4).CopyTo(buffer, 32);
        BitConverter.GetBytes((short)16).CopyTo(buffer, 34);
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(buffer, 36);
        BitConverter.GetBytes(dataBytes).CopyTo(buffer, 40);
        for (int i = 0; i < frames; i++)
        {
            short s = (short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * amplitude);
            BitConverter.GetBytes(s).CopyTo(buffer, 44 + i * 4);
            BitConverter.GetBytes(s).CopyTo(buffer, 46 + i * 4);
        }
        await File.WriteAllBytesAsync(path, buffer);
    }

    private static async Task RunSeparationDownloaderChecksAsync(string baseDirectory, Action<bool, string> check)
    {
        string downloaderRoot = Path.Combine(baseDirectory, "dl-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(downloaderRoot);
        try
        {
        await RunSeparationDownloaderChecksCoreAsync(downloaderRoot, check);
        }
        finally
        {
            try { if (Directory.Exists(downloaderRoot)) Directory.Delete(downloaderRoot, recursive: true); }
            catch { }
        }
    }

    private static async Task RunSeparationDownloaderChecksCoreAsync(string baseDirectory, Action<bool, string> check)
    {
        byte[] validPayload = [0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87, 0x98, 0xA9, 0xBA, 0xCB, 0xDC, 0xED, 0xFE, 0x0F];
        string validSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(validPayload));
        var spec = new SeparationModelSpec(
            Id: "test_model",
            FileName: "test_model.onnx",
            DisplayName: "Test Model",
            ShortLabel: "Test",
            Description: "Synthetic check model",
            NFft: 5120,
            HopLength: 1024,
            DimF: 2048,
            DimT: 256,
            Compensate: 1.0f,
            PrimaryIsInstrumental: true,
            HuggingFacePath: "org/repo/resolve/main/test_model.onnx",
            ExpectedBytes: validPayload.Length,
            ExpectedSha256: validSha);

        // 1. Oversized stream (> ExpectedBytes) aborts immediately and deletes .part / .mirror
        {
            string dir = Path.Combine(baseDirectory, "dl-oversize");
            using var http = new HttpClient(new MockDownloaderHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(new byte[64]))
                })));
            using var dl = new Vesper.App.Audio.SeparationModelDownloader(dir, http);
            Exception? caught = null;
            try { await dl.EnsureModelReadyAsync(spec); }
            catch (Exception ex) { caught = ex; }
            string target = dl.GetModelPath(spec);
            check(caught is InvalidOperationException && caught.InnerException is InvalidDataException
                && !File.Exists(target) && !File.Exists(target + ".part") && !File.Exists(target + ".part.mirror"),
                "模型下载超预期字节流立即中止并清理 .part 与镜像标记");
        }

        // 2a. Disallowed redirect (302 -> https://evil.example.com/x.onnx) is rejected
        {
            string dir = Path.Combine(baseDirectory, "dl-redirect-evil");
            var seenHosts = new List<string>();
            using var http = new HttpClient(new MockDownloaderHandler((req, _) =>
            {
                seenHosts.Add(req.RequestUri!.IdnHost);
                var resp = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://evil.example.com/x.onnx");
                return Task.FromResult(resp);
            }));
            using var dl = new Vesper.App.Audio.SeparationModelDownloader(dir, http);
            Exception? caught = null;
            try { await dl.EnsureModelReadyAsync(spec); }
            catch (Exception ex) { caught = ex; }
            check(caught is InvalidOperationException && caught.InnerException is InvalidDataException
                && !seenHosts.Contains("evil.example.com", StringComparer.OrdinalIgnoreCase),
                "模型下载 302 重定向至不受信任域名立即被拒且不发起目标请求");
        }

        // 2b. Allowed redirect (302 -> https://us.aws.cdn.hf.co/x.onnx) succeeds
        {
            string dir = Path.Combine(baseDirectory, "dl-redirect-hf");
            using var http = new HttpClient(new MockDownloaderHandler((req, _) =>
            {
                if (!req.RequestUri!.IdnHost.Equals("us.aws.cdn.hf.co", StringComparison.OrdinalIgnoreCase))
                {
                    var redirect = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://us.aws.cdn.hf.co/x.onnx");
                    return Task.FromResult(redirect);
                }
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(validPayload)
                });
            }));
            using var dl = new Vesper.App.Audio.SeparationModelDownloader(dir, http);
            string path = await dl.EnsureModelReadyAsync(spec);
            check((await File.ReadAllBytesAsync(path)).SequenceEqual(validPayload),
                "模型下载 302 重定向至 HuggingFace CDN (*.hf.co) 放行并完成校验");
        }

        // 3a. Mismatched 206 Content-Range discards stale .part and restarts clean full download
        {
            string dir = Path.Combine(baseDirectory, "dl-bad-range");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, spec.FileName);
            await File.WriteAllBytesAsync(target + ".part", [1, 2, 3, 4]);
            await File.WriteAllTextAsync(target + ".part.mirror", SeparationModelCatalog.MirrorBaseUrls[0]);

            int attempt = 0;
            bool secondHadNoRange = false;
            using var http = new HttpClient(new MockDownloaderHandler((req, _) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    var bad206 = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(validPayload)
                    };
                    bad206.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, validPayload.Length - 1, validPayload.Length);
                    return Task.FromResult(bad206);
                }
                secondHadNoRange = req.Headers.Range is null;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(validPayload)
                });
            }));
            using var dl = new Vesper.App.Audio.SeparationModelDownloader(dir, http);
            string path = await dl.EnsureModelReadyAsync(spec);
            check(attempt == 2 && secondHadNoRange
                && (await File.ReadAllBytesAsync(path)).SequenceEqual(validPayload)
                && !File.Exists(target + ".part") && !File.Exists(target + ".part.mirror"),
                "206 Content-Range 与断点不匹配时丢弃旧 .part 并回退全量重下");
        }

        // 3b. Mirror switch discards stale .part from previous mirror
        {
            string dir = Path.Combine(baseDirectory, "dl-mirror-switch");
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, spec.FileName);
            await File.WriteAllBytesAsync(target + ".part", [9, 9, 9, 9]);
            await File.WriteAllTextAsync(target + ".part.mirror", SeparationModelCatalog.MirrorBaseUrls[0]);

            bool fallbackHadNoRange = false;
            using var http = new HttpClient(new MockDownloaderHandler((req, _) =>
            {
                if (req.RequestUri!.AbsoluteUri.StartsWith(SeparationModelCatalog.MirrorBaseUrls[0], StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));

                fallbackHadNoRange = req.Headers.Range is null;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(validPayload)
                });
            }));
            using var dl = new Vesper.App.Audio.SeparationModelDownloader(dir, http);
            string path = await dl.EnsureModelReadyAsync(spec);
            check(fallbackHadNoRange && (await File.ReadAllBytesAsync(path)).SequenceEqual(validPayload),
                "切换备用镜像时自动丢弃前镜像残留 .part，避免跨源拼接");
        }

        // 4. Tampered cached model file (same length, different bytes + bumped LastWriteTimeUtc) forces SHA-256 recheck
        {
            string dir = Path.Combine(baseDirectory, "dl-tamper");
            int requests = 0;
            bool failRequests = false;
            using var http = new HttpClient(new MockDownloaderHandler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                if (failRequests)
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(validPayload)
                });
            }));
            using var dl = new Vesper.App.Audio.SeparationModelDownloader(dir, http);
            string path = await dl.EnsureModelReadyAsync(spec);
            await dl.EnsureModelReadyAsync(spec);
            bool hitBeforeTamper = requests == 1;

            byte[] tampered = (byte[])validPayload.Clone();
            tampered[0] ^= 0xFF;
            DateTime previousWrite = File.GetLastWriteTimeUtc(path);
            await File.WriteAllBytesAsync(path, tampered);
            File.SetLastWriteTimeUtc(path, previousWrite.AddSeconds(5));

            failRequests = true;
            bool tamperRejected = false;
            try { await dl.EnsureModelReadyAsync(spec); }
            catch (InvalidOperationException) { tamperRejected = true; }
            check(hitBeforeTamper && tamperRejected && requests > 1 && !File.Exists(path),
                "已缓存模型文件被同长度篡改且修改时间变化时强制重算 SHA-256 并拒绝损坏权重");
        }
    }

    private sealed class MockDownloaderHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
