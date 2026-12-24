using Vesper.Core;
using Vesper.App;

if (args.Contains("--monitoring-checks", StringComparer.Ordinal))
{
    int monitoringChecks = 0;
    void MonitoringCheck(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description); monitoringChecks++;
    }
    MonitoringBufferChecks.Run(MonitoringCheck);
    HowlingProtectorChecks.Run(MonitoringCheck);
    Console.WriteLine($"{monitoringChecks} monitoring checks passed.");
    return;
}

if (args.Contains("--search-benchmark", StringComparer.Ordinal))
{
    SearchChecks.Benchmark();
    return;
}

string root = Path.Combine(Path.GetTempPath(), "VesperChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int count = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    Console.WriteLine("PASS: " + description); count++;
}

try
{
    string first = Path.Combine(root, "disc-one");
    string second = Path.Combine(root, "disc-two");
    Directory.CreateDirectory(first); Directory.CreateDirectory(second);
    string a = Path.Combine(first, "测试歌曲.mp4");
    string b = Path.Combine(second, "同内容副本.mp4");
    await File.WriteAllTextAsync(a, "same media bytes");
    File.Copy(a, b);
    string other = Path.Combine(first, "下一首.mp4");
    await File.WriteAllTextAsync(other, "different media bytes");
    await File.WriteAllTextAsync(Path.Combine(first, "说明.txt"), "ignore");
    ScanResult scan = await LibraryScanner.ScanAsync([first, second, first], []);
    Check(scan.Songs.Count == 2 && scan.Songs.Single(s => s.Title == "测试歌曲").Sources.Count == 2,
        "相同内容跨目录合并，重复目录不重复收录，跳过非媒体文件");
    Song song = scan.Songs.Single(s => s.Title == "测试歌曲");
    Song next = scan.Songs.Single(s => s.Title == "下一首");
    File.Delete(a);
    Check(song.IsAvailable && song.AvailablePath == b, "一个来源丢失后使用另一有效来源");
    var state = new LibraryState { Directories = [first, second], Songs = scan.Songs, Favorites = [song.Id] };
    var store = new LibraryStore(Path.Combine(root, "data", "library.json"));
    await Task.WhenAll(store.SaveAsync(state), store.SaveAsync(state));
    LibraryState restored = await store.LoadAsync();
    Check(restored.Favorites.Contains(song.Id) && restored.Songs.Count == 2,
        "曲库与收藏持久化，并发保存不会破坏记录");
    ScanResult removedDirectory = await LibraryScanner.ScanAsync([first], scan.Songs);
    Check(!removedDirectory.Songs.Single(s => s.Id == song.Id).IsAvailable && File.Exists(b),
        "移除最后有效目录后保留不可用记录，不删除原文件");
    ScanResult recovered = await LibraryScanner.ScanAsync([first, second], removedDirectory.Songs);
    Check(recovered.Songs.Single(s => s.Id == song.Id).IsAvailable, "重新添加目录恢复原歌曲 ID");
    var queue = new PlaybackQueue();
    QueueEntry original = queue.Add(song); queue.Add(next); queue.Add(song);
    Check(queue.Pending.Count == 3 && queue.Pending[0].Id != queue.Pending[2].Id,
        "同曲重复点歌具有独立队列条目");
    Check(queue.StartNext(recovered.Songs, out _)?.Id == song.Id && queue.Pending.Count == 2,
        "开始演唱只取出队首，当前歌曲与待播分开");
    queue.MarkPlaying(); queue.MarkPaused();
    Check(queue.State == PlaybackState.Paused && queue.Current?.Id == original.Id,
        "暂停保持当前歌曲与待播顺序");
    queue.ExitSession();
    Check(queue.Current is null && queue.Pending[0].Id == original.Id && queue.Pending.Count == 3,
        "退出本场将当前歌曲放回队首，保留原顺序");
    File.Delete(b);
    Check(queue.StartNext(recovered.Songs, out int skipped)?.Id == next.Id && skipped == 1,
        "轮到已失效歌曲时跳过，播放下一有效歌曲");
    Check(queue.StartNext(recovered.Songs, out skipped) is null && skipped == 1
        && queue.State == PlaybackState.Idle && queue.Pending.Count == 0,
        "全部剩余歌曲失效时停止推进，进入等待状态");
    queue.Add(next);
    Check(queue.State == PlaybackState.Idle && queue.Current is null,
        "队列从空变为非空不会自动开唱");
    string histDir = Path.Combine(root, "hist-extra");
    Directory.CreateDirectory(histDir);
    string histFile = Path.Combine(histDir, "历史曲目.mp4");
    await File.WriteAllTextAsync(histFile, "history media bytes");
    Song histFirst = new("hist-first", "历史曲目", [histFile]);
    Song[] histCatalog = [histFirst, next];
    var historyQueue = new PlaybackQueue();
    QueueEntry firstHistEntry = historyQueue.Add(histFirst);
    QueueEntry secondHistEntry = historyQueue.Add(next);
    Check(historyQueue.StartNext(histCatalog, out _)?.Id == histFirst.Id && !historyQueue.HasPrevious,
        "首曲开唱时尚无上一首历史");
    Check(historyQueue.StartNext(histCatalog, out _)?.Id == next.Id && historyQueue.HasPrevious && historyQueue.HistoryCount == 1,
        "切至下一首后记录上一首历史");
    Check(historyQueue.StartPrevious(histCatalog, out _)?.Id == histFirst.Id
        && historyQueue.Current?.Id == firstHistEntry.Id
        && historyQueue.Pending.Count == 1 && historyQueue.Pending[0].Id == secondHistEntry.Id
        && !historyQueue.HasPrevious,
        "切回上一首恢复原曲目并将当前歌退回待播队首");
    Check(historyQueue.StartNext(histCatalog, out _)?.Id == next.Id && historyQueue.HasPrevious,
        "切回上一首后再按下一首可无缝续播原当前曲目");
    historyQueue.ExitSession();
    Check(!historyQueue.HasPrevious && historyQueue.HistoryCount == 0,
        "退出本场清空上一首历史记录");
    QueueChecks.Run(other, Check);
    await QueueChecks.RunPersistenceAsync(root, Check);
    Check(File.Exists(store.BackupPath), "多次保存后保留上一份曲库备份");
    await File.WriteAllTextAsync(Path.Combine(root, "data", "library.json"), "{ broken json");
    LibraryState recoveredFromBak = await store.LoadAsync();
    Check(store.RecoveredFromBackup
        && recoveredFromBak.Favorites.Contains(song.Id)
        && recoveredFromBak.Songs.Count == 2
        && !string.IsNullOrWhiteSpace(store.LastCorruptBackupPath)
        && File.Exists(store.LastCorruptBackupPath),
        "主曲库损坏且存在有效备份时自动从备份恢复并保留损坏副本");
    File.Delete(Path.Combine(root, "data", "library.json"));
    LibraryState recoveredMissingPrimary = await store.LoadAsync();
    Check(store.RecoveredFromBackup
        && store.LastCorruptBackupPath is null
        && File.Exists(Path.Combine(root, "data", "library.json"))
        && recoveredMissingPrimary.Favorites.Contains(song.Id)
        && recoveredMissingPrimary.Songs.Count == 2,
        "主曲库缺失且存在有效备份时自动从备份恢复并重建主记录");
    File.Delete(store.BackupPath);
    await File.WriteAllTextAsync(Path.Combine(root, "data", "library.json"), "{ broken json");
    bool rejected = false;
    try { await store.LoadAsync(); } catch (System.Text.Json.JsonException) { rejected = true; }
    Check(rejected, "损坏记录无可用备份时明确报错，不静默覆盖为空曲库");
    string uiStore = Path.Combine(root, "ui", "library.json");
    var model = new MainViewModel(uiStore);
    await model.InitializeAsync();
    Check(model.ShowHomeHint && model.CanManage && model.Results.Count == 0,
        "空曲库提示前往曲库页，初始化完成后允许导入");
    await model.AddDirectoryAsync(first);
    await model.AddDirectoryAsync(first + Path.DirectorySeparatorChar);
    Check(model.Directories.Count == 1 && model.Results.Count == 1 && !model.ShowHomeHint,
        "添加目录显示扫描结果，路径末尾分隔符不会重复收录目录");
    LibrarySongItem imported = model.Results.Single();
    await model.ToggleFavoriteAsync(imported);
    await model.RemoveDirectoryAsync(model.Directories.Single().Path);
    Check(File.Exists(other) && model.Results.Count == 0 && model.ShowHomeHint && model.Library.Favorites.Contains(imported.Song.Id),
        "移除目录保留硬盘歌曲与收藏，默认隐藏失效记录");
    model.HideUnavailable = false;
    Check(model.Results.Count == 1 && !model.Results[0].IsAvailable && model.Results[0].IsFavorite,
        "关闭隐藏选项可查看灰显的失效收藏歌曲");
    await model.AddDirectoryAsync(first);
    var reopened = new MainViewModel(uiStore);
    await reopened.InitializeAsync();
    Check(reopened.Results.Count == 1 && reopened.Results[0].IsFavorite && reopened.Directories.Count == 1,
        "重启恢复目录、歌曲与收藏，重新收录的文件恢复可用");
    await File.WriteAllTextAsync(uiStore, "{\"Directories\":null}");
    var recoveredVm = new MainViewModel(uiStore);
    await recoveredVm.InitializeAsync();
    Check(recoveredVm.Store.RecoveredFromBackup
        && recoveredVm.Results.Count == 1
        && recoveredVm.Results[0].IsFavorite
        && recoveredVm.CanManage
        && !recoveredVm.ReadOnly
        && recoveredVm.HasProblem,
        "结构损坏但存在有效备份时自动恢复曲库并保持可管理状态");
    File.Delete(uiStore + ".bak");
    await File.WriteAllTextAsync(uiStore, "{\"Directories\":null}");
    string originalRecord = await File.ReadAllTextAsync(uiStore);
    var broken = new MainViewModel(uiStore);
    await broken.InitializeAsync();
    await broken.AddDirectoryAsync(first);
    Check(broken.ReadOnly && broken.HasProblem && !broken.CanManage
        && await File.ReadAllTextAsync(uiStore) == originalRecord,
        "无可用备份时结构损坏的曲库进入只读状态，拒绝导入且保留原记录");
    var legacyPreferences = System.Text.Json.JsonSerializer.Deserialize<ShellPreferences>("{\"PaneOpen\":false,\"SystemAccent\":true}");
    Check(legacyPreferences is { PaneOpen: false, SystemAccent: true, HideUnavailable: true, OfflineMode: false, PreferOnlineArtworkOverLocal: false, AutoCheckUpdates: true, IgnoredUpdateVersion: "", SingingExitKey: "Escape", SingingReturnKey: "Back", SingingPreviousKey: "PageUp", SingingNextKey: "PageDown", SingingPauseKey: "Space" },
        "旧偏好记录保留主题和导航选择，新增隐藏不可用、离线/封面/自动检查更新与默认演唱快捷键均正确补全");
    string preferenceJson = System.Text.Json.JsonSerializer.Serialize(new ShellPreferences(false, true, false,
        SingingExitKey: "F10", SingingReturnKey: "B", SingingPreviousKey: "Left", SingingNextKey: "Right", SingingPauseKey: "P",
        OfflineMode: true, PreferOnlineArtworkOverLocal: true, AutoCheckUpdates: false, IgnoredUpdateVersion: "v0.1.4"));
    var roundTripPrefs = System.Text.Json.JsonSerializer.Deserialize<ShellPreferences>(preferenceJson);
    Check(roundTripPrefs is { HideUnavailable: false, OfflineMode: true, PreferOnlineArtworkOverLocal: true, AutoCheckUpdates: false, IgnoredUpdateVersion: "v0.1.4", SingingExitKey: "F10", SingingReturnKey: "B", SingingPreviousKey: "Left", SingingNextKey: "Right", SingingPauseKey: "P" },
        "设置中的隐藏不可用选项、离线/封面/更新偏好与自定义演唱快捷键均可保存并恢复");
    await LibraryScanChecks.RunAsync(root, Check);
    await LocalInstrumentalMatcherChecks.RunAsync(root, Check);
    AudioEngineCoreChecks.Run(Check);
    await FavoriteChecks.RunAsync(root, Check);
    await SongDetailsChecks.RunAsync(root, Check);
    ListCoverChecks.Run(Check);
    MonitoringBufferChecks.Run(Check);
    VocalReverbChecks.Run(Check);
    HowlingProtectorChecks.Run(Check);
    HeroPaletteChecks.Run(Check);
    await CatalogChecks.RunAsync(root, Check);
    AlbumTrackLayoutChecks.Run(Check);
    await BackgroundVideoChecks.RunAsync(root, Check);
    await BackgroundVideoQueueChecks.RunAsync(root, Check);
    await AlbumArtworkChecks.RunAsync(root, Check);
    await EmbeddedAudioArtworkChecks.RunAsync(root, Check);
    await LibraryEnrichmentChecks.RunAsync(Check);
    await EnrichmentModelChecks.RunAsync(root, Check);
    await SongAssetStateChecks.RunAsync(root, Check);
    await AutomaticLookupChecks.RunAsync(root, Check);
    await OnlineArtistProfileChecks.RunAsync(Check);
    ArtistBannerFramingChecks.Run(Check);
    ArtistNameSplitterChecks.Run(Check);
    await ArtworkDiskCacheChecks.RunAsync(root, Check);
    await AdditionalSourceChecks.RunAsync(Check);
    await AdditionalSourceCancellationChecks.RunAsync(Check);
    await AdditionalSourceCacheBoundChecks.RunAsync(Check);
    await Vesper.Core.Checks.SeparationCoreChecks.RunAsync(root, Check);
    Vesper.Core.Checks.QueueAccompanimentChecks.Run(Check);
    Vesper.Core.Checks.BackgroundActivityChecks.Run(Check);
    LyricsDisplayChecks.Run(Check);
    await OverviewChecks.RunAsync(root, Check);
    MatroskaChecks.Run(Check);
    SearchChecks.Run(Check);
    await SearchChecks.RunRequestGateAsync(Check);
    await SearchChecks.RunModelAsync(root, Check);
    model.BeginMetadataRead();
    Check(model.HasBackgroundActivity && !model.Idle && model.CanManage && model.ActivityLabel == "读取歌曲资料",
        "画质与艺人资料读取也纳入后台仪表，并保持目录操作可用");
    model.EndMetadataRead();
    Check(model.Idle && !model.HasBackgroundActivity, "资料读取完成后仪表恢复就绪状态");
    var activity = new ActivityStatusPresenter();
    var scanning = new ActivitySnapshot(true, "正在扫描", "扫描进度", "\uE73E");
    var metadata = new ActivitySnapshot(true, "读取资料", "资料进度", "\uE73E");
    var ready = new ActivitySnapshot(false, "就绪", "任务已完成", "\uE73E");
    Check(activity.Request(scanning, TimeSpan.Zero) && activity.IsBusy, "首个后台状态可立即显示");
    activity.Request(metadata, TimeSpan.FromMilliseconds(100));
    activity.Request(ready, TimeSpan.FromMilliseconds(200));
    Check(!activity.Flush(TimeSpan.FromMilliseconds(999)) && activity.Label == "正在扫描" && activity.IsBusy,
        "不足一秒时文字与忙碌图形均保持原状态，不随实时报告闪动");
    Check(activity.Flush(TimeSpan.FromSeconds(1)) && activity.Label == "就绪" && activity.Idle,
        "一秒后合并到最新状态，跳过已经过期的中间任务");
    activity.Request(scanning, TimeSpan.FromMilliseconds(1001));
    Check(!activity.Flush(TimeSpan.FromMilliseconds(1999)) && activity.Idle
        && activity.Flush(TimeSpan.FromSeconds(2)) && activity.IsBusy,
        "包括就绪在内的每个已展示状态均至少保留一秒");

    string freshLocalAppData = Path.Combine(root, "local-fresh");
    string expectedFreshTarget = Path.Combine(freshLocalAppData, "Vesper", "library.json");
    Check(LibraryStore.ResolveDefaultPath(freshLocalAppData) == expectedFreshTarget && !File.Exists(expectedFreshTarget),
        "全新安装解析默认曲库路径至 Vesper\\library.json");

    string migrateLocalAppData = Path.Combine(root, "local-migrate");
    string legacyLibraryPath = Path.Combine(migrateLocalAppData, "Vesper", "Prototype", "library.json");
    string migratedTargetPath = Path.Combine(migrateLocalAppData, "Vesper", "library.json");
    Directory.CreateDirectory(Path.GetDirectoryName(legacyLibraryPath)!);
    await new LibraryStore(legacyLibraryPath).SaveAsync(new LibraryState { Directories = [first], Songs = [song] });
    string resolvedMigratedPath = LibraryStore.ResolveDefaultPath(migrateLocalAppData);
    LibraryState migratedState = await new LibraryStore(resolvedMigratedPath).LoadAsync();
    Check(resolvedMigratedPath == migratedTargetPath && File.Exists(migratedTargetPath)
        && File.Exists(legacyLibraryPath) && migratedState.Songs.Any(s => s.Id == song.Id),
        "首次启动从旧 Prototype 路径安全迁移曲库并保留原文件备份");

    string existingLocalAppData = Path.Combine(root, "local-existing");
    string existingLegacyPath = Path.Combine(existingLocalAppData, "Vesper", "Prototype", "library.json");
    string existingTargetPath = Path.Combine(existingLocalAppData, "Vesper", "library.json");
    Directory.CreateDirectory(Path.GetDirectoryName(existingLegacyPath)!);
    await new LibraryStore(existingLegacyPath).SaveAsync(new LibraryState { Directories = [first], Songs = [song] });
    await new LibraryStore(existingTargetPath).SaveAsync(new LibraryState { Directories = [second], Songs = [next] });
    string resolvedExistingPath = LibraryStore.ResolveDefaultPath(existingLocalAppData);
    LibraryState existingState = await new LibraryStore(resolvedExistingPath).LoadAsync();
    Check(resolvedExistingPath == existingTargetPath && existingState.Songs.Single().Id == next.Id,
        "新路径已存在曲库时不回退或覆盖为旧 Prototype 记录");

    Vesper.Core.Checks.SingingSeparationWaitChecks.Run(Check);
    Vesper.Core.Checks.StoragePathChecks.Run(root, Check);
    await Vesper.Core.Checks.AppUpdateChecks.RunAsync(root, Check);

    Console.WriteLine($"{count} checks passed.");
}
finally
{
    // 仅清理本测试通过 Guid 创建的临时目录。
    if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(root).StartsWith("VesperChecks-", StringComparison.Ordinal))
        Directory.Delete(root, recursive: true);
}
