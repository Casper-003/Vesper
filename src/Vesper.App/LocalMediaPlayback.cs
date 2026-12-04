using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vesper.App.Audio;
using Vesper.Core;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Vesper.App;

// Owned by the UI thread. Routes audio through FFmpeg + WasapiAudioEngine when available,
// keeping muted MediaPlayer for MV hardware video decoding and automatic fallback.
internal sealed class LocalMediaPlayback : IDisposable
{
    private readonly DispatcherQueue dispatcher;
    private readonly MonitoringPanel? audioHost;
    private readonly bool isSingingChannel;
    private readonly DispatcherTimer avSyncTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    private DecodedAudioDeck? deck;
    private MediaPlayer? player;
    private MediaSource? source;
    private MediaPlayerElement? surface;
    private TaskCompletionSource? preparing;
    private long revision;
    private bool disposed;
    private bool playing;
    private bool hasDeckVideo;
    private bool fallbackMode;
    private string fallbackReason = "";

    private double volume = .6;
    private bool muted;
    private double appliedPlaybackRate = 1.0;

    public event Action? Ended;
    public event Action<string>? Failed;
    public event Action? StateChanged;

    public LocalMediaPlayback(DispatcherQueue dispatcher, MonitoringPanel? audioHost = null, bool isSingingChannel = false)
    {
        this.dispatcher = dispatcher;
        this.audioHost = audioHost;
        this.isSingingChannel = isSingingChannel;
        avSyncTimer.Tick += OnAvSyncTick;
    }

    public TimeSpan Position => deck is not null ? deck.Position : (player?.PlaybackSession.Position ?? TimeSpan.Zero);
    public TimeSpan Duration => deck is not null
        ? (deck.Duration > TimeSpan.Zero ? deck.Duration : (player?.PlaybackSession.NaturalDuration ?? TimeSpan.Zero))
        : (player?.PlaybackSession.NaturalDuration ?? TimeSpan.Zero);
    public MediaPlaybackState State => deck is not null
        ? (preparing is not null ? MediaPlaybackState.Opening : playing ? MediaPlaybackState.Playing : MediaPlaybackState.Paused)
        : (player?.PlaybackSession.PlaybackState ?? MediaPlaybackState.None);
    public uint VideoWidth => deck is not null
        ? (hasDeckVideo ? (player?.PlaybackSession.NaturalVideoWidth is > 0 ? player.PlaybackSession.NaturalVideoWidth : deck.VideoWidth) : 0)
        : (player?.PlaybackSession.NaturalVideoWidth ?? 0);
    public uint VideoHeight => deck is not null
        ? (hasDeckVideo ? (player?.PlaybackSession.NaturalVideoHeight is > 0 ? player.PlaybackSession.NaturalVideoHeight : deck.VideoHeight) : 0)
        : (player?.PlaybackSession.NaturalVideoHeight ?? 0);

    public IReadOnlyList<FfmpegAudioTrackInfo> Tracks => deck?.Tracks ?? [];
    public int ActiveTrackIndex => deck?.ActiveTrackIndex ?? -1;
    public StereoChannelMode ChannelMode => deck?.ChannelMode ?? StereoChannelMode.Stereo;
    public AccompanimentMode AccompanimentMode => deck?.AccompanimentMode ?? AccompanimentMode.Original;
    public int KeyShiftSemitones => deck?.KeyShiftSemitones ?? 0;
    public string? ExternalInstrumentalPath => deck?.ExternalInstrumentalPath;
    public bool IsAiBlendActive => deck?.IsAiBlendActive ?? false;
    public string? AiBlendInstrumentalPath => deck?.AiBlendInstrumentalPath;
    public bool IsUsingCompatibilityFallback => fallbackMode;
    public string CompatibilityFallbackReason => fallbackReason;

    public double Volume
    {
        get => volume;
        set
        {
            VerifyAccess();
            volume = Math.Clamp(value, 0, 1);
            ApplyHostGain();
            if (player is not null && !hasDeckVideo) player.Volume = volume;
        }
    }

    public bool IsMuted
    {
        get => muted;
        set
        {
            VerifyAccess();
            muted = value;
            ApplyHostGain();
            if (player is not null && !hasDeckVideo) player.IsMuted = value;
        }
    }

    private void ApplyHostGain()
    {
        if (audioHost is null) return;
        float effective = muted ? 0f : (float)volume;
        if (isSingingChannel) audioHost.SetSingingPlaybackGain(effective);
        else audioHost.SetPreviewPlaybackGain(effective);
    }

    public void Seek(TimeSpan position)
    {
        VerifyAccess();
        if (preparing is not null) throw new InvalidOperationException("媒体尚未准备完成。");
        TimeSpan clamped = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, Duration.Ticks));

        if (deck is not null)
        {
            deck.Seek(clamped);
            if (player is { PlaybackSession.CanSeek: true })
            {
                player.PlaybackSession.Position = clamped;
                if (appliedPlaybackRate != 1.0)
                {
                    player.PlaybackSession.PlaybackRate = 1.0;
                    appliedPlaybackRate = 1.0;
                }
            }
            return;
        }

        var current = ReadyPlayer();
        if (!current.PlaybackSession.CanSeek) return;
        current.PlaybackSession.Position = clamped;
    }

    public void SetAudioConfiguration(
        int? trackIndex = null,
        StereoChannelMode? channelMode = null,
        AccompanimentMode? accompanimentMode = null,
        string? externalInstrumentalPath = null,
        bool updateExternalPath = false,
        bool isAiSyncedBlend = false,
        bool slowAutoFadeIn = false)
    {
        VerifyAccess();
        if (deck is null) return;
        deck.SetAudioConfiguration(trackIndex, channelMode, accompanimentMode, externalInstrumentalPath, updateExternalPath, isAiSyncedBlend, slowAutoFadeIn);
        StateChanged?.Invoke();
    }

    public void RebindAiBlendPath(string newPath)
    {
        VerifyAccess();
        deck?.RebindAiBlendPath(newPath);
        StateChanged?.Invoke();
    }

    public void SetKeyShift(int semitones)
    {
        VerifyAccess();
        if (deck is null) return;
        deck.SetKeyShift(semitones);
        StateChanged?.Invoke();
    }

    public void Attach(MediaPlayerElement? target)
    {
        VerifyAccess();
        if (ReferenceEquals(surface, target)) return;
        surface?.SetMediaPlayer(null);
        surface = target;
        if (surface is not null)
        {
            surface.AreTransportControlsEnabled = false;
            surface.SetMediaPlayer(player);
        }
    }

    public async Task PrepareAsync(string path, CancellationToken cancellationToken = default)
    {
        VerifyAccess();
        Stop();
        long request = revision;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            string fullPath = Path.GetFullPath(path);
            if (audioHost is not null && FfmpegRuntime.IsAvailable)
            {
                FfmpegAudioDecoder? probed = null;
                try
                {
                    probed = await Task.Run(() => new FfmpegAudioDecoder(fullPath), timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                    if (request != revision)
                    {
                        probed.Dispose();
                        throw new OperationCanceledException("Playback replaced.");
                    }

                    if (probed.Tracks.Count == 0 && probed.HasVideo)
                    {
                        // Video-only files (e.g. synthesized check MP4) run cleanly on MediaPlayer directly.
                        probed.Dispose();
                        probed = null;
                        fallbackMode = false;
                        fallbackReason = "";
                        await PrepareMediaPlayerAsync(fullPath, request, mutedVideoOnly: false, timeout.Token);
                        return;
                    }

                    if (probed.Tracks.Count == 0)
                    {
                        probed.Dispose();
                        probed = null;
                        throw new InvalidOperationException("文件不含音频流。");
                    }
                }
                catch (OperationCanceledException)
                {
                    probed?.Dispose();
                    throw;
                }
                catch
                {
                    probed?.Dispose();
                    probed = null;
                    fallbackMode = true;
                    fallbackReason = "当前文件使用系统兼容解码，暂不支持升降调与独占混音";
                    await PrepareMediaPlayerAsync(fullPath, request, mutedVideoOnly: false, timeout.Token);
                    StateChanged?.Invoke();
                    return;
                }

                // Output initialization errors (e.g., Exclusive busy 0x8889000A) must surface directly
                // rather than silently dropping Exclusive mode.
                int outputRate;
                try
                {
                    outputRate = await audioHost.EnsureOutputReadyAsync(timeout.Token);
                }
                catch
                {
                    probed.Dispose();
                    throw;
                }

                if (request != revision || disposed)
                {
                    probed.Dispose();
                    throw new OperationCanceledException("Playback replaced.");
                }

                var createdDeck = new DecodedAudioDeck(dispatcher, fullPath, probed, outputRate, enablePitchShift: isSingingChannel);
                createdDeck.Ended += () =>
                {
                    if (request == revision && !disposed)
                    {
                        playing = false;
                        avSyncTimer.Stop();
                        player?.Pause();
                        Ended?.Invoke();
                    }
                };
                createdDeck.Failed += message =>
                {
                    if (request != revision || disposed) return;
                    Stop();
                    Failed?.Invoke(message);
                };

                deck = createdDeck;
                hasDeckVideo = createdDeck.HasVideo;
                fallbackMode = false;
                fallbackReason = "";
                ApplyHostGain();
                createdDeck.Start();

                if (isSingingChannel) audioHost.AttachSingingDeck(createdDeck);
                else audioHost.AttachPreviewDeck(createdDeck);

                if (hasDeckVideo)
                {
                    await PrepareMediaPlayerAsync(fullPath, request, mutedVideoOnly: true, timeout.Token);
                }

                StateChanged?.Invoke();
                return;
            }

            if (audioHost is not null && !FfmpegRuntime.IsAvailable)
            {
                fallbackMode = true;
                fallbackReason = FfmpegRuntime.DiagnosticMessage;
            }
            else
            {
                fallbackMode = false;
                fallbackReason = "";
            }

            await PrepareMediaPlayerAsync(fullPath, request, mutedVideoOnly: false, timeout.Token);
            StateChanged?.Invoke();
        }
        catch
        {
            if (request == revision) Stop();
            throw;
        }
    }

    private async Task PrepareMediaPlayerAsync(string fullPath, long request, bool mutedVideoOnly, CancellationToken token)
    {
        // StorageFile opens a local file without converting # or % into URI syntax.
        StorageFile file = await StorageFile.GetFileFromPathAsync(fullPath).AsTask(token);
        token.ThrowIfCancellationRequested();
        if (request != revision) throw new OperationCanceledException("Playback replaced.");

        var current = new MediaPlayer
        {
            AutoPlay = false,
            IsLoopingEnabled = false,
            Volume = mutedVideoOnly ? 0 : volume,
            IsMuted = mutedVideoOnly || muted
        };
        player = current;
        current.CommandManager.IsEnabled = false;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        preparing = completion;
        current.MediaOpened += (_, _) => completion.TrySetResult();
        current.MediaFailed += (_, args) =>
        {
            var error = new InvalidOperationException($"无法播放本地媒体：{args.Error} ({args.ExtendedErrorCode?.HResult:X8})");
            completion.TrySetException(error);
            if (!mutedVideoOnly)
            {
                dispatcher.TryEnqueue(() =>
                {
                    if (request != revision || disposed) return;
                    Stop();
                    Failed?.Invoke(error.Message);
                });
            }
        };
        if (!mutedVideoOnly)
        {
            current.MediaEnded += (_, _) => dispatcher.TryEnqueue(() =>
            {
                if (request == revision && !disposed) Ended?.Invoke();
            });
        }
        source = MediaSource.CreateFromStorageFile(file);
        surface?.SetMediaPlayer(current);
        current.Source = source;
        await completion.Task.WaitAsync(token);
        if (request != revision) throw new OperationCanceledException("Playback replaced.");
        preparing = null;
        appliedPlaybackRate = 1.0;
    }

    public void Play()
    {
        VerifyAccess();
        if (preparing is not null) throw new InvalidOperationException("媒体尚未准备完成。");
        if (deck is not null)
        {
            playing = true;
            ApplyHostGain();
            deck.Play();
            if (player is not null)
            {
                player.IsMuted = true;
                player.Volume = 0;
                player.Play();
                avSyncTimer.Start();
            }
            return;
        }
        ReadyPlayer().Play();
    }

    public void Pause()
    {
        VerifyAccess();
        if (preparing is not null) throw new InvalidOperationException("媒体尚未准备完成。");
        if (deck is not null)
        {
            playing = false;
            avSyncTimer.Stop();
            deck.Pause();
            player?.Pause();
            return;
        }
        ReadyPlayer().Pause();
    }

    private void OnAvSyncTick(object? sender, object e)
    {
        if (disposed || !playing || deck is null || !hasDeckVideo || player is null || preparing is not null)
            return;

        TimeSpan audioPos = deck.Position;
        TimeSpan videoPos = player.PlaybackSession.Position;
        double drift = (videoPos - audioPos).TotalSeconds;
        double absDrift = Math.Abs(drift);

        if (player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing
            && audioPos < Duration - TimeSpan.FromMilliseconds(200))
        {
            player.Play();
        }

        double desiredRate;
        if (absDrift < 0.045)
        {
            desiredRate = 1.0;
        }
        else if (absDrift <= 0.180)
        {
            desiredRate = drift > 0 ? 0.97 : 1.03;
        }
        else
        {
            if (player.PlaybackSession.CanSeek) player.PlaybackSession.Position = audioPos;
            desiredRate = 1.0;
        }

        if (Math.Abs(appliedPlaybackRate - desiredRate) > 0.001)
        {
            try
            {
                player.PlaybackSession.PlaybackRate = desiredRate;
                appliedPlaybackRate = desiredRate;
            }
            catch
            {
                // Ignore if platform rejects rate adjustment on a specific stream.
            }
        }
    }

    private MediaPlayer ReadyPlayer() => player is not null && preparing is null
        ? player : throw new InvalidOperationException("媒体尚未准备完成。");

    public void Stop()
    {
        VerifyAccess();
        revision++;
        avSyncTimer.Stop();
        playing = false;
        hasDeckVideo = false;
        fallbackMode = false;
        fallbackReason = "";
        appliedPlaybackRate = 1.0;
        preparing?.TrySetCanceled();
        preparing = null;

        if (deck is { } previousDeck)
        {
            deck = null;
            if (audioHost is not null)
            {
                if (isSingingChannel) audioHost.AttachSingingDeck(null);
                else audioHost.AttachPreviewDeck(null);
            }
            previousDeck.Dispose();
        }

        surface?.SetMediaPlayer(null);
        if (player is { } previous)
        {
            player = null;
            previous.Pause();
            previous.Source = null;
            previous.Dispose();
        }
        source?.Dispose();
        source = null;
    }

    private void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!dispatcher.HasThreadAccess) throw new InvalidOperationException("Playback requires the UI thread.");
    }

    public void Dispose()
    {
        if (disposed) return;
        Stop();
        surface = null;
        disposed = true;
    }
}
