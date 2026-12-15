using System.Net;
using Vesper.Core;

internal static class ArtworkDiskCacheChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        string directory = Path.Combine(root, "artwork-cache");
        int requests = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0]) });
        }));
        var cache = new ArtworkDiskCache(client, directory);
        var url = new Uri("https://coverartarchive.org/release/test/front-500");
        string path = await cache.GetAsync(url);
        string again = await cache.GetAsync(url);
        check(path == again && requests == 1 && (await File.ReadAllBytesAsync(path)).SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })
            && Path.GetFileNameWithoutExtension(path).Length == 64 && !Directory.EnumerateFiles(directory, "*.tmp").Any(),
            "图片缓存用原URL哈希兼容磁盘记录，重复获取只读磁盘且原子发布后无临时文件");

        check(ArtworkDiskCache.IsAllowed(new Uri("https://p1.music.126.net/a"))
            && ArtworkDiskCache.IsAllowed(new Uri("https://cdn-images.dzcdn.net/a"))
            && ArtworkDiskCache.IsAllowed(new Uri("https://commons.wikimedia.org/wiki/Special:FilePath/Test.jpg?width=600"))
            && ArtworkDiskCache.IsAllowed(new Uri("https://upload.wikimedia.org/wikipedia/commons/test.jpg"))
            && ArtworkDiskCache.IsAllowed(new Uri("https://thumb.wikimedia.org/wikipedia/commons/thumb/test.jpg"))
            && !ArtworkDiskCache.IsAllowed(new Uri("https://thumb.wikimedia.org.example.com/test.jpg"))
            && !ArtworkDiskCache.IsAllowed(new Uri("http://coverartarchive.org/a"))
            && !ArtworkDiskCache.IsAllowed(new Uri("https://coverartarchive.org.example.com/a"))
            && !ArtworkDiskCache.IsAllowed(new Uri("https://example.com/a"))
            && !ArtworkDiskCache.IsAllowed(new Uri("https://user@coverartarchive.org/a"))
            && !ArtworkDiskCache.IsAllowed(new Uri("https://coverartarchive.org:444/a")),
            "图片只接受已接入来源的HTTPS地址，拒绝相似恶意域名、凭据和非标准端口");
        await File.WriteAllBytesAsync(path, []);
        await cache.GetAsync(url);
        check(requests == 2 && new FileInfo(path).Length == 4, "空的旧图片缓存会重新下载，不永久保留损坏占位");

        await CheckConcurrencyAsync(root, check);
        await CheckPriorityAndThumbnailsAsync(root, check);
        await CheckFailuresAsync(root, check);
        await CheckMissingCacheAsync(root, check);
        await CheckSecurityGuardsAsync(root, check);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CheckConcurrencyAsync(string root, Action<bool, string> check)
    {
        int started = 0, active = 0, maximum = 0, maximumBuffer = 0;
        var fourStarted = Signal(); var release = Signal();
        using var client = new HttpClient(new Handler((_, _) =>
        {
            int count = Interlocked.Increment(ref active);
            int seen;
            do { seen = maximum; } while (count > seen && Interlocked.CompareExchange(ref maximum, count, seen) != seen);
            if (Interlocked.Increment(ref started) == 4) fourStarted.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new GeneratedStream(48 * 1024, release.Task,
                    () => Interlocked.Decrement(ref active), length => maximumBuffer = Math.Max(maximumBuffer, length)))
            });
        }));
        var cache = new ArtworkDiskCache(client, Path.Combine(root, "artwork-concurrency"));
        // Select different stripes so the first four requests can use all foreground stream slots.
        var urls = Enumerable.Range(0, 200).Select(i => new Uri("https://coverartarchive.org/release/bounded-" + i + "/front-500"))
            .GroupBy(uri => Convert.ToByte(Path.GetFileName(cache.GetCachePath(uri))[..2], 16) % 16)
            .Take(8).Select(group => group.First()).ToArray();
        var tasks = urls.Select(uri => cache.GetAsync(uri)).ToArray();
        await fourStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicate = cache.GetAsync(urls[0]);
        check(started == 4 && active == 4, "图片缓存前台最多4路并发，其他图片等待而不创建额外响应缓冲");
        release.TrySetResult();
        await Task.WhenAll(tasks.Append(duplicate)).WaitAsync(TimeSpan.FromSeconds(5));
        check(maximum == 4 && active == 0 && started == urls.Length && maximumBuffer <= 16384
            && await duplicate == await tasks[0],
            "图片下载始终保持前台最多四路和16KiB读取块，同URL并发请求合并且不保留已完成任务");
    }

    private static async Task CheckPriorityAndThumbnailsAsync(string root, Action<bool, string> check)
    {
        string dir = Path.Combine(root, "artwork-priority");
        var probeCache = new ArtworkDiskCache(new HttpClient(), dir);
        var distinctUrls = Enumerable.Range(0, 200)
            .Select(i => new Uri($"https://coverartarchive.org/release/prio-{i}/front-500"))
            .GroupBy(uri => Convert.ToByte(Path.GetFileName(probeCache.GetCachePath(uri))[..2], 16) % 16)
            .Take(5)
            .Select(group => group.First())
            .ToArray();
        var names = new[] { "bg1", "bg2", "bg3", "fg1", "fg2" };
        var urlMap = names.Zip(distinctUrls).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal);
        var keyByPath = names.ToDictionary(name => urlMap[name].AbsolutePath, name => name, StringComparer.Ordinal);

        var order = new List<string>();
        var gates = names.ToDictionary(name => name, _ => Signal(), StringComparer.Ordinal);
        var startedSignals = names.ToDictionary(name => name, _ => Signal(), StringComparer.Ordinal);
        using var client = new HttpClient(new Handler((request, _) =>
        {
            string key = keyByPath[request.RequestUri!.AbsolutePath];
            lock (order) order.Add(key);
            startedSignals[key].TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new GeneratedStream(8, gates[key].Task))
            });
        }));
        var cache = new ArtworkDiskCache(client, dir);

        var bg1 = cache.GetAsync(urlMap["bg1"], ArtworkDownloadPriority.Background);
        var bg2 = cache.GetAsync(urlMap["bg2"], ArtworkDownloadPriority.Background);
        Task? bg3 = null, fg1 = null, fg2 = null;
        try
        {
            await Task.WhenAll(startedSignals["bg1"].Task, startedSignals["bg2"].Task).WaitAsync(TimeSpan.FromSeconds(5));

            bg3 = cache.GetAsync(urlMap["bg3"], ArtworkDownloadPriority.Background);
            await Task.Delay(25);
            bool bg3HeldAt2 = !startedSignals["bg3"].Task.IsCompleted;

            fg1 = cache.GetAsync(urlMap["fg1"], ArtworkDownloadPriority.Foreground);
            fg2 = cache.GetAsync(urlMap["fg2"], ArtworkDownloadPriority.Foreground);
            await Task.WhenAll(startedSignals["fg1"].Task, startedSignals["fg2"].Task).WaitAsync(TimeSpan.FromSeconds(5));
            bool fgPreempted = bg3HeldAt2 && !startedSignals["bg3"].Task.IsCompleted;

            gates["bg1"].TrySetResult();
            gates["bg2"].TrySetResult();
            await Task.WhenAll(bg1, bg2).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(25);
            bool bg3StillWaitingForFg = !startedSignals["bg3"].Task.IsCompleted;

            gates["fg1"].TrySetResult();
            gates["fg2"].TrySetResult();
            await Task.WhenAll(fg1, fg2).WaitAsync(TimeSpan.FromSeconds(5));
            await startedSignals["bg3"].Task.WaitAsync(TimeSpan.FromSeconds(5));
            gates["bg3"].TrySetResult();
            await bg3.WaitAsync(TimeSpan.FromSeconds(5));

            check(fgPreempted && bg3StillWaitingForFg && order.Last() == "bg3",
                "后台预热最多2路且遇前台下载立即让路，待全部前台请求完成后再恢复后台队列");
        }
        finally
        {
            foreach (var gate in gates.Values) gate.TrySetResult();
            await Task.WhenAll(new[] { bg1, bg2, bg3, fg1, fg2 }.OfType<Task>());
        }

        Uri thumbUrl = urlMap["bg1"];
        string thumbPath = cache.GetThumbnailCachePath(thumbUrl);
        await cache.WriteFileAtomicallyAsync(thumbPath, [9, 8, 7]);
        check(cache.TryGetCachedThumbnailPath(thumbUrl, out string resolvedThumb) && resolvedThumb == thumbPath
            && (await File.ReadAllBytesAsync(resolvedThumb)).SequenceEqual(new byte[] { 9, 8, 7 }),
            "轻缩略图磁盘路径可原子写入并命中复用");

        string localA = cache.GetLocalThumbnailCachePath("C:\\Music\\track.flac", 1024, 100);
        string localB = cache.GetLocalThumbnailCachePath("C:\\Music\\track.flac", 1024, 200);
        await cache.WriteFileAtomicallyAsync(localA, [1, 2]);
        await cache.WriteLocalThumbnailMissingMarkerAsync("C:\\Music\\track.flac", 2048, 300);
        check(localA != localB
            && cache.TryGetCachedLocalThumbnailPath("c:\\music\\track.flac", 1024, 100, out _)
            && !cache.TryGetCachedLocalThumbnailPath("C:\\Music\\track.flac", 1024, 200, out _)
            && cache.HasLocalThumbnailMissingMarker("C:\\Music\\track.flac", 2048, 300),
            "本地内嵌缩略图按路径长度与修改时间键隔离，源文件变化自动失效并支持无封面负缓存标记");
    }

    private static async Task CheckFailuresAsync(string root, Action<bool, string> check)
    {
        string directory = Path.Combine(root, "artwork-failures");
        int maximumBuffer = 0;
        using var oversizedClient = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new GeneratedStream(ArtworkDiskCache.MaximumBytes + 1, observe: length => maximumBuffer = Math.Max(maximumBuffer, length)))
        })));
        var cache = new ArtworkDiskCache(oversizedClient, directory);
        var url = new Uri("https://coverartarchive.org/release/oversized/front-500");
        bool rejected = false;
        try { await cache.GetAsync(url); } catch (InvalidDataException) { rejected = true; }
        check(rejected && maximumBuffer <= 16384 && !Directory.EnumerateFiles(directory).Any(),
            "无Content-Length的超8MiB图片仍被流式上限拒绝，清理部分文件且不分配整图数组");

        var entered = Signal(); var release = Signal();
        using var cancellationClient = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new GeneratedStream(10, release.Task, observe: _ => entered.TrySetResult())) })));
        var cancelCache = new ArtworkDiskCache(cancellationClient, directory);
        using var cancellation = new CancellationTokenSource();
        var pending = cancelCache.GetAsync(url, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        bool cancelled = false;
        try { await pending; } catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && !Directory.EnumerateFiles(directory).Any(), "取消图片下载释放流及并发位置，清理未完成磁盘文件");

        release.TrySetResult();
        await cancelCache.GetAsync(url);
        check(new FileInfo(cancelCache.GetCachePath(url)).Length == 10, "取消不记为成功或永久失败，相同图片稍后可以正常缓存");

        using var errorClient = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        var failedCache = new ArtworkDiskCache(errorClient, directory);
        var failedUrl = new Uri("https://coverartarchive.org/release/failure/front-500");
        bool failed = false;
        try { await failedCache.GetAsync(failedUrl); } catch (HttpRequestException) { failed = true; }
        check(failed && !File.Exists(failedCache.GetCachePath(failedUrl)) && !Directory.EnumerateFiles(directory, "*.tmp").Any(),
            "HTTP失败不发布成功缓存、不留下临时文件");

        using var htmlClient = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("<html>upstream error</html>", System.Text.Encoding.UTF8, "text/html") })));
        var htmlCache = new ArtworkDiskCache(htmlClient, directory);
        bool htmlRejected = false;
        try { await htmlCache.GetAsync(failedUrl); } catch (InvalidDataException) { htmlRejected = true; }
        check(htmlRejected && !File.Exists(htmlCache.GetCachePath(failedUrl)) && !Directory.EnumerateFiles(directory, "*.tmp").Any(),
            "HTTP200的HTML错误页拒绝写入图片缓存，避免错误响应永久占用头像缓存");
    }

    private static async Task CheckMissingCacheAsync(string root, Action<bool, string> check)
    {
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Gone })
        {
            int requests = 0;
            bool available = false;
            var clock = new ManualClock();
            using var client = new HttpClient(new Handler((_, _) =>
            {
                requests++;
                return Task.FromResult(available ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0]) }
                    : new HttpResponseMessage(status));
            }));
            string directory = Path.Combine(root, "artwork-missing-" + (int)status);
            var cache = new ArtworkDiskCache(client, directory, clock);
            var url = new Uri("https://coverartarchive.org/release/missing/front-1200");
            async Task<bool> MissingAsync(ArtworkDiskCache current)
            {
                try { await current.GetAsync(url); return false; }
                catch (HttpRequestException ex) { return ex.StatusCode == status; }
            }
            bool firstMissing = await MissingAsync(cache);
            clock.Advance(TimeSpan.FromDays(13) + TimeSpan.FromHours(23));
            bool repeatedMissing = await MissingAsync(new ArtworkDiskCache(client, directory, clock));
            check(firstMissing && repeatedMissing && cache.IsKnownMissing(url) && requests == 1 && !Directory.EnumerateFiles(directory, "*.tmp").Any(),
                $"图片{(int)status}确定性缺失持久缓存14天，新缓存实例重复请求保持原状态且不再次联网");
            clock.Advance(TimeSpan.FromHours(1));
            bool expiredMissing = await MissingAsync(cache);
            check(expiredMissing && requests == 2, $"图片{(int)status}14天负缓存到期后才重新联网检查，不永久阻止恢复");

            // Explicit user refresh can clear the missing marker immediately
            cache.ClearMissingMarker(url);
            available = true;
            await cache.GetAsync(url);
            check(requests == 3 && !cache.IsKnownMissing(url) && new FileInfo(cache.GetCachePath(url)).Length == 4,
                $"显式清理图片{(int)status}负缓存后可立即重新联网拉取");
            available = false;

            string cached = cache.GetCachePath(url);
            await File.WriteAllBytesAsync(cached, [3]);
            string retained = await cache.GetAsync(url);
            check(requests == 3 && new FileInfo(retained).Length == 1, $"图片{(int)status}负缓存不会盖过已有有效图片");
            File.Delete(retained);
            clock.Advance(TimeSpan.FromDays(14));
            available = true;
            await cache.GetAsync(url);
            check(requests == 4 && new FileInfo(retained).Length == 4 && !File.Exists(retained + ".missing"),
                $"图片{(int)status}来源恢复后可重新缓存，成功图片移除旧负缓存标记");
        }
    }

    private static async Task CheckSecurityGuardsAsync(string root, Action<bool, string> check)
    {
        string directory = Path.Combine(root, "artwork-security");
        bool NoTempFiles() => !Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*.tmp").Any();
        byte[] jpegSample = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];
        byte[] pngSample = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        byte[] webpSample = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x18, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];

        // 1. Disallowed 302 redirects (loopback & arbitrary external host)
        foreach (string evilTarget in new[] { "https://127.0.0.1/evil.jpg", "https://evil.example.com/a.jpg" })
        {
            var seenHosts = new List<string>();
            using var redirectClient = new HttpClient(new Handler((req, _) =>
            {
                seenHosts.Add(req.RequestUri!.IdnHost);
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri(evilTarget);
                return Task.FromResult(resp);
            }));
            var cache = new ArtworkDiskCache(redirectClient, directory);
            var url = new Uri($"https://coverartarchive.org/release/evil-{Uri.EscapeDataString(evilTarget)}/front-500");
            bool rejected = false;
            try { await cache.GetAsync(url); } catch (InvalidDataException) { rejected = true; }
            check(rejected && seenHosts.Count == 1 && !File.Exists(cache.GetCachePath(url)) && NoTempFiles(),
                $"图片 302 重定向到不受信任主机 {evilTarget} 被立即拦截，不发起后续请求且不留缓存或临时文件");
        }

        // 2. Auto-redirected final RequestUri check (defense-in-depth when caller passes AllowAutoRedirect = true client)
        using (var autoRedirectClient = new HttpClient(new Handler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(jpegSample),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example.com/a.jpg")
            };
            return Task.FromResult(resp);
        })))
        {
            var cache = new ArtworkDiskCache(autoRedirectClient, directory);
            var url = new Uri("https://coverartarchive.org/release/auto-redirect-evil/front-500");
            bool rejected = false;
            try { await cache.GetAsync(url); } catch (InvalidDataException) { rejected = true; }
            check(rejected && !File.Exists(cache.GetCachePath(url)) && NoTempFiles(),
                "图片响应最终 RequestUri 落在非白名单域名时仍被拦截");
        }

        // 3. Allowed 307 redirect from coverartarchive.org to *.archive.org
        {
            var seenUris = new List<string>();
            using var archiveClient = new HttpClient(new Handler((req, _) =>
            {
                seenUris.Add(req.RequestUri!.AbsoluteUri);
                if (req.RequestUri.IdnHost.Equals("coverartarchive.org", StringComparison.OrdinalIgnoreCase))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                    redirect.Headers.Location = new Uri("https://ia800100.us.archive.org/1/items/mbid/front.jpg");
                    return Task.FromResult(redirect);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(jpegSample)
                });
            }));
            var cache = new ArtworkDiskCache(archiveClient, directory);
            var url = new Uri("https://coverartarchive.org/release/mbid-ok/front-500");
            string cachedPath = await cache.GetAsync(url);
            check(seenUris.Count == 2
                && seenUris[1] == "https://ia800100.us.archive.org/1/items/mbid/front.jpg"
                && (await File.ReadAllBytesAsync(cachedPath)).SequenceEqual(jpegSample),
                "coverartarchive.org 307 重定向至 *.archive.org 镜像正常放行并缓存");
        }

        // 4. application/octet-stream carrying non-image bytes rejected; JPEG/PNG/WebP accepted
        foreach (byte[] badPayload in new[]
        {
            System.Text.Encoding.UTF8.GetBytes("<html>not an image</html>"),
            [(byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00]
        })
        {
            using var badClient = new HttpClient(new Handler((_, _) =>
            {
                var content = new ByteArrayContent(badPayload);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }));
            var cache = new ArtworkDiskCache(badClient, directory);
            var url = new Uri($"https://coverartarchive.org/release/bad-{badPayload[0]}/front-500");
            bool rejected = false;
            try { await cache.GetAsync(url); } catch (InvalidDataException) { rejected = true; }
            check(rejected && !File.Exists(cache.GetCachePath(url)) && NoTempFiles(),
                "application/octet-stream 携带非图片魔数载荷被拒绝且不发布缓存文件");
        }

        foreach (var (label, payload) in new[] { ("JPEG", jpegSample), ("PNG", pngSample), ("WebP", webpSample) })
        {
            using var goodClient = new HttpClient(new Handler((_, _) =>
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }));
            var cache = new ArtworkDiskCache(goodClient, directory);
            var url = new Uri($"https://coverartarchive.org/release/good-{label}/front-500");
            string cachedPath = await cache.GetAsync(url);
            check((await File.ReadAllBytesAsync(cachedPath)).SequenceEqual(payload),
                $"application/octet-stream 携带合法 {label} 文件头可正常通过校验并缓存");
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset current = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => current;
        internal void Advance(TimeSpan amount) => current += amount;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class GeneratedStream(long length, Task? hold = null, Action? onDispose = null, Action<int>? observe = null) : Stream
    {
        private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0];
        private long remaining = length;
        private long emitted;
        private bool disposed;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            observe?.Invoke(buffer.Length);
            if (hold is not null) await hold.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, remaining);
            buffer.Span[..count].Clear();
            for (int i = 0; i < count && emitted + i < JpegHeader.Length; i++)
                buffer.Span[i] = JpegHeader[emitted + i];
            emitted += count;
            remaining -= count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (!disposed) { disposed = true; onDispose?.Invoke(); }
            base.Dispose(disposing);
        }
    }
}
