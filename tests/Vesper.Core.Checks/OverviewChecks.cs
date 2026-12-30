using Vesper.App;
using Vesper.Core;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

internal static class OverviewChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var preferences = new SongColumnPreferences(ShowYear: true);
        SongColumnLayout Table(double width, SongTableKind kind = SongTableKind.Catalog) => new(preferences, kind, width);
        check(Table(960).Visible.SequenceEqual([0, 1, 2, 3, 4, 5]) && Table(600).Visible.SequenceEqual([0, 1, 2, 3, 5])
            && Table(520).Visible.SequenceEqual([0, 1, 2, 5]) && Table(415).Visible.SequenceEqual([0, 1, 5]),
            "窄屏依次隐藏年份、作曲家和专辑");
        check(Table(960, SongTableKind.Artist).Widths[1] == 0 && Table(960, SongTableKind.Album).Widths[2] == 0,
            "实体页隐藏重复列");
        var wide = Table(960);
        var adjusted = wide.Drag(1, 33);
        var json = System.Text.Json.JsonSerializer.Serialize(new ShellPreferences(SongColumns: adjusted));
        var restored = System.Text.Json.JsonSerializer.Deserialize<ShellPreferences>(json)!.SongColumns!;
        var resized = new SongColumnLayout(restored, SongTableKind.Catalog, 960);
        check(Math.Abs(resized.Widths[1] - wide.Widths[1] - 33) < .001 && Math.Abs(resized.Widths[2] - wide.Widths[2] + 33) < .001
            && Math.Abs(resized.Widths[0] - wide.Widths[0]) < .001 && Math.Abs(resized.Widths.Sum() - 960) < .001,
            "拖动只调整相邻两列，保存后比例保持且铺满");
        check(restored.ResetWidths() == preferences && new SongColumnLayout(wide.Drag(0, -9999), SongTableKind.Catalog, 960).Widths[0] >= 149.999
            && Math.Abs(Table(185).Widths.Sum() - 185) < .001, "最小列宽保护、极窄不溢出、恢复默认保留选项");
        var sample = new LibrarySongItem(new Song("sample", "标题", []));
        check(sample.DurationText == "—" && sample.AlbumDisplay == "—", "缺失时长和专辑显示占位符");
        var changed = new HashSet<string?>();
        sample.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        foreach (var (seconds, display) in new[] { (-1d, "—"), (double.NaN, "—"), (double.PositiveInfinity, "—"), (double.NegativeInfinity, "—"), (double.MaxValue, "—"), (9.8, "0:09"), (59.9, "0:59"), (3599d, "59:59"), (3600d, "1:00:00"), (90061d, "25:01:01") })
        {
            sample.ApplyDetails(new(Local: new(Album: "  专辑  ", DurationSeconds: seconds)));
            check(sample.DurationText == display && sample.AlbumDisplay == "专辑", $"列表时长和专辑格式化 {display}");
        }
        check(changed.Contains(nameof(sample.DurationText)) && changed.Contains(nameof(sample.AlbumDisplay)), "异步资料回填通知列表显示字段");
        foreach (double scale in new[] { 1, 1.25, 1.5, 1.75, 2 })
            check(Math.Abs(ShellMetrics.Seam(scale) * scale - 4) < .0001, $"壳层缝隙在 {scale:P0} 下为四个物理像素");
        check(ShellMetrics.Seam(3) == 2 && ShellMetrics.Seam(.5) == 4 && ShellMetrics.Seam(double.NaN) == 4,
            "超出常规缩放范围时保持缝隙上下限");

        byte[] pixels = [0, 0, 0, 255, 255, 255, 255, 255, 40, 80, 190, 255, 42, 82, 192, 255, 255, 0, 0, 0];
        check(CoverPalette.DominantArgb(pixels) == 0xFFBF5129,
            "封面主色忽略透明像素及黑白边缘，采用主要色群的平均颜色");
        check(CoverPalette.DominantArgb([255, 255, 255, 255]) == 0xFFFFFFFF
            && CoverPalette.DominantArgb([]) == 0xFF48545C,
            "单色封面及空图片使用稳定回退色");

        CheckCatalogAmbientPalette(check);

        string folder = Path.Combine(root, "overview-media");
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 240; i++)
            await File.WriteAllTextAsync(Path.Combine(folder, $"Track {i:D3}.mp3"), "sample " + i);
        using var model = new MainViewModel(Path.Combine(root, "overview.json"));
        await model.InitializeAsync(); await model.AddDirectoryAsync(folder);
        var original = model.Results.ToArray();
        int notifications = 0;
        model.Results.CollectionChanged += (_, _) => notifications++;
        model.SetPresentationScrolling(true);
        for (int i = 0; i < original.Length; i++)
            model.ApplyLocalMetadata(original[i], original[i].Song.Sources[0], new($"Title {239 - i:D3}", "Artist"));
        check(notifications == 0 && model.Results.SequenceEqual(original) && original[0].Title == "Title 239",
            "滚动期间批量资料回填更新可见文字，不移动或重建歌曲集合");
        await model.SaveOnlineMetadataAsync(original[0].Song.Id, new("AAA online", "Online artist"));
        check(notifications == 0 && original[0].ArtistDetail == "Online artist",
            "联网结果在滚动期间仍可保存和显示，不触发整库重排");
        model.SetPresentationScrolling(false);
        check(model.Results[0] == original[0] && model.Results[1] == original[^1]
            && model.Results.Select(row => row.Title).SequenceEqual(model.Results.Select(row => row.Title).Order(StringComparer.CurrentCultureIgnoreCase)),
            "滚动结束后统一恢复歌名排序，保持原有行对象");
        int settled = notifications;
        model.SetPresentationScrolling(false);
        check(notifications == settled, "空闲状态重复通知不再次触发集合变更");

        int titleNotifications = 0, artistNotifications = 0, requests = 0;
        original[1].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibrarySongItem.Title)) titleNotifications++;
            if (e.PropertyName == nameof(LibrarySongItem.Artist)) artistNotifications++;
        };
        model.ApplyLocalMetadata(original[1], original[1].Song.Sources[0], new(original[1].Title, "Changed artist"));
        check(titleNotifications == 0 && artistNotifications == 1,
            "只补全艺人时不重复通知歌名与无关字段，避免整行重新布局");
        model.DetailsPresentationInvalidated += (_, _) => requests++;
        var beforeBatch = model.Results.ToArray();
        notifications = 0;
        model.ApplyLocalMetadata(original[1], original[1].Song.Sources[0], new("AAA batched 1", "Changed artist"));
        model.ApplyLocalMetadata(original[2], original[2].Song.Sources[0], new("AAA batched 2", "Changed artist"));
        check(requests == 1 && notifications == 0 && model.Results.SequenceEqual(beforeBatch),
            "空闲时同一批后台标题更新只请求一次重排，不逐个修改集合");
        model.FlushDetailsPresentation();
        check(model.Results[0] == original[1] && model.Results[1] == original[2],
            "合并刷新后采用最终标题排序，资料回填仍使用原行对象");

        CheckMinimalCollectionChanges(check);
    }

    private static void CheckCatalogAmbientPalette(Action<bool, string> check)
    {
        static (double H, double S, double L) ToHsl(uint argb)
        {
            double r = ((argb >> 16) & 0xFF) / 255d, g = ((argb >> 8) & 0xFF) / 255d, b = (argb & 0xFF) / 255d;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            double l = (max + min) / 2d, d = max - min;
            if (d < 1e-6) return (0, 0, l);
            double s = l > 0.5 ? d / (2d - max - min) : d / (max + min);
            double h = max == r ? ((g - b) / d + (g < b ? 6d : 0d)) * 60d
                : max == g ? ((b - r) / d + 2d) * 60d
                : ((r - g) / d + 4d) * 60d;
            return (h, s, l);
        }
        static uint FromHsl(double h, double s, double l)
        {
            h = ((h % 360d) + 360d) % 360d;
            double c = (1d - Math.Abs(2d * l - 1d)) * s;
            double x = c * (1d - Math.Abs((h / 60d) % 2d - 1d));
            double m = l - c / 2d;
            (double r, double g, double b) = h switch
            {
                < 60d => (c, x, 0d), < 120d => (x, c, 0d), < 180d => (0d, c, x),
                < 240d => (0d, x, c), < 300d => (x, 0d, c), _ => (c, 0d, x)
            };
            static byte Byte(double v) => (byte)Math.Clamp((int)Math.Round(v * 255d), 0, 255);
            return 0xFF000000u | (uint)Byte(r + m) << 16 | (uint)Byte(g + m) << 8 | Byte(b + m);
        }
        static double ArcDistance(double a, double b)
        {
            double diff = Math.Abs(((a - b + 540d) % 360d) - 180d);
            return diff;
        }
        static double Luminance(uint argb)
        {
            static double Linear(byte v)
            {
                double s = v / 255d;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear((byte)(argb >> 16)) + 0.7152 * Linear((byte)(argb >> 8)) + 0.0722 * Linear((byte)argb);
        }
        static double Contrast(uint a, uint b)
        {
            double l1 = Luminance(a), l2 = Luminance(b);
            return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
        }

        var empty = CoverPalette.SynthesizeCatalogSwatches([]);
        var grays = CoverPalette.SynthesizeCatalogSwatches([0xFF000000, 0xFF404040, 0xFF888888, 0xFFFFFFFF, 0x40FF0000]);
        check(empty.Primary is null && empty.Secondary is null && grays.Primary is null && grays.Secondary is null,
            "空曲库或黑白灰及低透明样本回退为空配色");

        uint blue = FromHsl(215, 0.85, 0.50);
        uint red = FromHsl(5, 0.90, 0.50);
        var blueDominant = CoverPalette.SynthesizeCatalogSwatches([blue, blue, blue, blue, blue, red]);
        check(blueDominant.Primary is { } bp && ArcDistance(ToHsl(bp).H, 215) < 12
            && blueDominant.Secondary is { } bs && ArcDistance(ToHsl(bp).H, ToHsl(bs).H) is >= 19 and <= 50,
            "多数蓝封面加少量红封面不被拉成泥灰且次色相保持和谐邻近区间");

        var wrapped = CoverPalette.SynthesizeCatalogSwatches([FromHsl(355, 0.85, 0.50), FromHsl(5, 0.85, 0.50)]);
        check(wrapped.Primary is { } wp && ArcDistance(ToHsl(wp).H, 0) < 8,
            "跨越 0 度的红紫样本正确沿圆弧收敛到 0 度附近");

        bool readable = true;
        bool lowSat = true;
        bool bottomTransparent = true;
        for (int step = 0; step <= 360; step += 30)
        {
            CatalogSwatchPair input = step == 360 ? default : new(FromHsl(step, 1.0, 0.50), FromHsl((step + 35) % 360, 1.0, 0.50));
            foreach (bool dark in new[] { true, false })
            {
                var ambient = HeroPalette.CreateCatalogAmbient(dark, input);
                bottomTransparent &= ambient.BottomAlpha == 0;
                double sat = ToHsl(ambient.Top).S;
                double chroma = (Math.Max((ambient.Top >> 16) & 0xFF, Math.Max((ambient.Top >> 8) & 0xFF, ambient.Top & 0xFF))
                    - Math.Min((ambient.Top >> 16) & 0xFF, Math.Min((ambient.Top >> 8) & 0xFF, ambient.Top & 0xFF))) / 255d;
                lowSat &= chroma <= 0.14 && sat <= (dark ? 0.26 : 0.36);
                double contrast = Contrast(ambient.Top, dark ? 0xFFFFFFFFu : 0xFF1A1A1Au);
                readable &= contrast >= 7.0;
            }
        }
        check(bottomTransparent && lowSat && readable,
            "曲库柔和渐变在全色环与默认回退下保持低饱和、底边全透明且满足 WCAG AAA 7:1 对比度");
    }

    private static void CheckMinimalCollectionChanges(Action<bool, string> check)
    {
        LibrarySongItem Row(int index) => new(new Song($"row-{index}", $"Track {index:D4}", []));
        var items = Enumerable.Range(0, 1007).Select(Row).ToArray();
        var rows = new ObservableCollection<LibrarySongItem>(items);
        int moves = 0, removes = 0, adds = 0, resets = 0;
        rows.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Move) moves++;
            if (e.Action == NotifyCollectionChangedAction.Remove) removes++;
            if (e.Action == NotifyCollectionChangedAction.Add) adds++;
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };
        var shifted = items.Skip(1).Append(items[0]).ToArray();
        int reported = MainViewModel.SyncRows(rows, shifted);
        check(rows.SequenceEqual(shifted) && reported == 1 && moves == 1 && adds == 0 && removes == 0 && resets == 0,
            "1007 首曲库中首项改名移至末尾只发一次 Move，不移动其余 1006 行");
        moves = 0;
        reported = MainViewModel.SyncRows(rows, items);
        check(rows.SequenceEqual(items) && reported == 1 && moves == 1,
            "末项移回首位也只发一次 Move，保留歌曲对象和集合");
        moves = 0;
        var afterRemoval = items.Where(item => !ReferenceEquals(item, items[503])).ToArray();
        reported = MainViewModel.SyncRows(rows, afterRemoval);
        check(rows.SequenceEqual(afterRemoval) && reported == 0 && moves == 0 && removes == 1 && adds == 0 && resets == 0,
            "删除中间歌曲仅发一次 Remove，不让后半张列表逐行 Move");

        var small = items.Take(5).ToArray();
        var mixed = new[] { small[4], Row(2000), small[1], small[3], Row(2001), small[0] };
        var mixedRows = new ObservableCollection<LibrarySongItem>(small);
        reported = MainViewModel.SyncRows(mixedRows, mixed);
        check(mixedRows.SequenceEqual(mixed) && reported == 2,
            "混合插入、移除和重排时保留已有顺序子集，以两次 Move 完成所需排列");

        // Independent quadratic reference for randomized mixed changes guards the binary-search LIS diff.
        bool correct = true;
        var random = new Random(6635);
        for (int pass = 0; pass < 80 && correct; pass++)
        {
            var baseline = Enumerable.Range(0, 37).Select(Row).OrderBy(_ => random.Next()).ToArray();
            var desired = baseline.Where(_ => random.Next(5) != 0).Concat(Enumerable.Range(50, 6).Select(Row))
                .OrderBy(_ => random.Next()).ToArray();
            var oldOrder = baseline.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
            int[] sequence = desired.Where(oldOrder.ContainsKey).Select(item => oldOrder[item]).ToArray();
            int[] longest = new int[sequence.Length];
            for (int i = 0; i < sequence.Length; i++)
            {
                longest[i] = 1;
                for (int j = 0; j < i; j++) if (sequence[j] < sequence[i]) longest[i] = Math.Max(longest[i], longest[j] + 1);
            }
            var actual = new ObservableCollection<LibrarySongItem>(baseline);
            int changes = MainViewModel.SyncRows(actual, desired);
            correct = actual.SequenceEqual(desired) && changes == sequence.Length - longest.DefaultIfEmpty(0).Max();
        }
        check(correct, "随机混合变更保持最终对象顺序，Move 次数达到最长有序子集所需的最小值");
    }
}
