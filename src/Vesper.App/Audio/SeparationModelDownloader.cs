using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed record ModelDownloadProgress(
    long DownloadedBytes,
    long TotalBytes,
    string MirrorHost,
    bool IsVerifying = false);

internal sealed class SeparationModelDownloader : IDisposable
{
    private const int MaxRedirects = 5;
    private readonly string modelsDir;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly ConcurrentDictionary<string, VerifiedFileStamp> verifiedSessionHashes = new(StringComparer.OrdinalIgnoreCase);

    private sealed record VerifiedFileStamp(string Sha256, long Length, long LastWriteUtcTicks);

    public string ModelsDirectory => modelsDir;

    public SeparationModelDownloader(string? modelsDirectory = null, HttpClient? httpClient = null)
    {
        modelsDir = Path.GetFullPath(modelsDirectory ?? AppStoragePaths.GetFixedModelsDirectory());
        ownsHttp = httpClient is null;
        http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        if (ownsHttp)
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Vesper-KTV/1.0 (+https://github.com/Casper-003/Vesper)");
    }

    internal static bool IsAllowedModelUri(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true }
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0)
        {
            return false;
        }

        string host = uri.IdnHost;
        return MatchesDomainOrSubdomain(host, "hf-mirror.com")
            || MatchesDomainOrSubdomain(host, "huggingface.co")
            || MatchesDomainOrSubdomain(host, "hf.co");
    }

    private static bool MatchesDomainOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    public string GetModelPath(SeparationModelSpec spec) => Path.Combine(modelsDir, spec.FileName);

    public bool IsModelPresentQuick(SeparationModelSpec spec)
    {
        try
        {
            var info = new FileInfo(GetModelPath(spec));
            return info.Exists && info.Length == spec.ExpectedBytes;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public long GetPartialDownloadBytes(SeparationModelSpec spec)
    {
        try
        {
            var info = new FileInfo(GetModelPath(spec) + ".part");
            return info.Exists && info.Length > 0 && info.Length < spec.ExpectedBytes ? info.Length : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    public bool DeleteModelFiles(SeparationModelSpec spec, out string? errorMessage)
    {
        errorMessage = null;
        string targetPath = GetModelPath(spec);
        string tempPath = targetPath + ".part";
        string mirrorMarkerPath = tempPath + ".mirror";

        verifiedSessionHashes.TryRemove(targetPath, out _);
        DeleteFileBestEffort(tempPath);
        DeleteFileBestEffort(mirrorMarkerPath);

        if (!File.Exists(targetPath))
            return true;

        try
        {
            File.Delete(targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errorMessage = $"无法删除模型文件 {spec.FileName}（可能正被占用）：{ex.Message}";
            return false;
        }
    }

    public async Task<string> EnsureModelReadyAsync(
        SeparationModelSpec spec,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(modelsDir);
        string targetPath = GetModelPath(spec);

        if (File.Exists(targetPath))
        {
            var info = new FileInfo(targetPath);
            if (info.Length == spec.ExpectedBytes)
            {
                if (verifiedSessionHashes.TryGetValue(targetPath, out var stamp)
                    && stamp.Length == info.Length
                    && stamp.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks
                    && string.Equals(stamp.Sha256, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return targetPath;
                }

                string existingSha = await ComputeSha256Async(targetPath, ct).ConfigureAwait(false);
                if (string.Equals(existingSha, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    var finalInfo = new FileInfo(targetPath);
                    verifiedSessionHashes[targetPath] = new VerifiedFileStamp(existingSha, finalInfo.Length, finalInfo.LastWriteTimeUtc.Ticks);
                    return targetPath;
                }
            }

            // Corrupted or mismatched weight file: remove before re-downloading.
            DeleteFileBestEffort(targetPath);
            verifiedSessionHashes.TryRemove(targetPath, out _);
        }

        string tempPath = targetPath + ".part";
        string mirrorMarkerPath = tempPath + ".mirror";
        bool switchedMirror = false;
        Exception? lastError = null;

        foreach (string host in SeparationModelCatalog.MirrorBaseUrls)
        {
            Uri initialUri = new($"{host}/{spec.HuggingFacePath}");
            try
            {
                if (File.Exists(tempPath))
                {
                    string? recordedMirror = null;
                    if (File.Exists(mirrorMarkerPath))
                    {
                        try { recordedMirror = (await File.ReadAllTextAsync(mirrorMarkerPath, ct).ConfigureAwait(false)).Trim(); }
                        catch (IOException) { }
                    }

                    if (switchedMirror || !string.Equals(recordedMirror, host, StringComparison.OrdinalIgnoreCase))
                    {
                        DeleteFileBestEffort(tempPath);
                        DeleteFileBestEffort(mirrorMarkerPath);
                    }
                }
                else
                {
                    DeleteFileBestEffort(mirrorMarkerPath);
                }

                long existingLen = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;
                if (existingLen > spec.ExpectedBytes)
                {
                    DeleteFileBestEffort(tempPath);
                    DeleteFileBestEffort(mirrorMarkerPath);
                    existingLen = 0;
                }

                await File.WriteAllTextAsync(mirrorMarkerPath, host, ct).ConfigureAwait(false);

                using var resp = await SendWithSafeRedirectsAsync(initialUri, existingLen > 0 ? existingLen : null, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    DeleteFileBestEffort(tempPath);
                    existingLen = 0;
                    using var retryResp = await SendWithSafeRedirectsAsync(initialUri, null, ct).ConfigureAwait(false);
                    retryResp.EnsureSuccessStatusCode();
                    long retryTotal = retryResp.Content.Headers.ContentLength ?? spec.ExpectedBytes;
                    await DownloadStreamToPartAsync(retryResp, tempPath, mirrorMarkerPath, append: false, 0, retryTotal, spec.ExpectedBytes, host, progress, ct).ConfigureAwait(false);
                }
                else if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    var cr = resp.Content.Headers.ContentRange;
                    bool validRange = existingLen > 0
                        && cr is { HasRange: true }
                        && string.Equals(cr.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                        && cr.From == existingLen
                        && (!cr.Length.HasValue || cr.Length.Value == spec.ExpectedBytes);

                    if (validRange)
                    {
                        long totalBytes = (resp.Content.Headers.ContentLength ?? (spec.ExpectedBytes - existingLen)) + existingLen;
                        await DownloadStreamToPartAsync(resp, tempPath, mirrorMarkerPath, append: true, existingLen, totalBytes, spec.ExpectedBytes, host, progress, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        DeleteFileBestEffort(tempPath);
                        existingLen = 0;
                        using var retryResp = await SendWithSafeRedirectsAsync(initialUri, null, ct).ConfigureAwait(false);
                        retryResp.EnsureSuccessStatusCode();
                        if (retryResp.StatusCode == HttpStatusCode.PartialContent)
                            throw new InvalidDataException("服务器在全量请求下返回了分片响应。");
                        long retryTotal = retryResp.Content.Headers.ContentLength ?? spec.ExpectedBytes;
                        await DownloadStreamToPartAsync(retryResp, tempPath, mirrorMarkerPath, append: false, 0, retryTotal, spec.ExpectedBytes, host, progress, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    resp.EnsureSuccessStatusCode();
                    long totalBytes = resp.Content.Headers.ContentLength ?? spec.ExpectedBytes;
                    await DownloadStreamToPartAsync(resp, tempPath, mirrorMarkerPath, append: false, 0, totalBytes, spec.ExpectedBytes, host, progress, ct).ConfigureAwait(false);
                }

                var partInfo = new FileInfo(tempPath);
                if (partInfo.Length != spec.ExpectedBytes)
                {
                    DeleteFileBestEffort(tempPath);
                    DeleteFileBestEffort(mirrorMarkerPath);
                    throw new InvalidDataException($"下载模型大小不匹配（实际 {partInfo.Length} 字节，预期 {spec.ExpectedBytes} 字节）。");
                }

                string shortHost = host.Replace("https://", "", StringComparison.OrdinalIgnoreCase);
                progress?.Report(new ModelDownloadProgress(spec.ExpectedBytes, spec.ExpectedBytes, shortHost, IsVerifying: true));
                string sha = await ComputeSha256Async(tempPath, ct).ConfigureAwait(false);
                if (!string.Equals(sha, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    DeleteFileBestEffort(tempPath);
                    DeleteFileBestEffort(mirrorMarkerPath);
                    throw new InvalidDataException($"模型 SHA-256 校验失败（{sha}）。");
                }

                File.Move(tempPath, targetPath, overwrite: true);
                DeleteFileBestEffort(mirrorMarkerPath);
                var finalInfo = new FileInfo(targetPath);
                verifiedSessionHashes[targetPath] = new VerifiedFileStamp(sha, finalInfo.Length, finalInfo.LastWriteTimeUtc.Ticks);
                return targetPath;
            }
            catch (OperationCanceledException)
            {
                throw; // Keep .part and .part.mirror for resume on next request.
            }
            catch (Exception ex)
            {
                lastError = ex;
                switchedMirror = true;
                DeleteFileBestEffort(tempPath);
                DeleteFileBestEffort(mirrorMarkerPath);
            }
        }

        throw new InvalidOperationException(
            $"无法下载模型 {spec.FileName}（{lastError?.Message}）。可检查网络后重试，或手动放置校验通过的权重至 {modelsDir}。",
            lastError);
    }

    private async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(Uri initialUri, long? rangeStart, CancellationToken ct)
    {
        if (!IsAllowedModelUri(initialUri))
            throw new InvalidDataException($"模型下载地址不在允许的域名范围内：{initialUri}");

        Uri currentUri = initialUri;
        for (int hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (rangeStart is > 0)
                req.Headers.Range = new RangeHeaderValue(rangeStart, null);

            var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            try
            {
                if (IsRedirectStatus(resp.StatusCode) && resp.Headers.Location is { } location)
                {
                    if (hop >= MaxRedirects)
                        throw new InvalidDataException("模型下载重定向次数过多。");

                    Uri nextUri = new(currentUri, location);
                    if (!IsAllowedModelUri(nextUri))
                        throw new InvalidDataException($"模型下载重定向到了不受信任的地址：{nextUri}");

                    resp.Dispose();
                    currentUri = nextUri;
                    continue;
                }

                Uri finalUri = resp.RequestMessage?.RequestUri ?? currentUri;
                if (!IsAllowedModelUri(finalUri))
                    throw new InvalidDataException($"模型下载最终地址不在允许的域名范围内：{finalUri}");

                return resp;
            }
            catch
            {
                resp.Dispose();
                throw;
            }
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    private static async Task DownloadStreamToPartAsync(
        HttpResponseMessage resp,
        string tempPath,
        string mirrorMarkerPath,
        bool append,
        long initialBytes,
        long totalBytes,
        long expectedBytes,
        string host,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } contentLen
            && (append ? initialBytes + contentLen : contentLen) > expectedBytes)
        {
            DeleteFileBestEffort(tempPath);
            DeleteFileBestEffort(mirrorMarkerPath);
            throw new InvalidDataException($"模型下载超出预期大小（上限 {expectedBytes} 字节），已中止。");
        }

        byte[] buffer = new byte[65536];
        long downloaded = initialBytes;
        long lastReportTick = Environment.TickCount64;
        string shortHost = host.Replace("https://", "", StringComparison.OrdinalIgnoreCase);

        progress?.Report(new ModelDownloadProgress(downloaded, totalBytes, shortHost));

        bool overflowed = false;
        await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var fileStream = new FileStream(
            tempPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65536,
            useAsync: true))
        {
            int read;
            while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (downloaded + read > expectedBytes)
                {
                    overflowed = true;
                    break;
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;

                long now = Environment.TickCount64;
                if (now - lastReportTick >= 150)
                {
                    lastReportTick = now;
                    progress?.Report(new ModelDownloadProgress(downloaded, totalBytes, shortHost));
                }
            }

            if (!overflowed)
            {
                await fileStream.FlushAsync(ct).ConfigureAwait(false);
                fileStream.Flush(flushToDisk: true);
            }
        }

        if (overflowed)
        {
            DeleteFileBestEffort(tempPath);
            DeleteFileBestEffort(mirrorMarkerPath);
            throw new InvalidDataException($"模型下载超出预期大小（上限 {expectedBytes} 字节），已中止。");
        }

        progress?.Report(new ModelDownloadProgress(downloaded, totalBytes, shortHost));
    }

    private static void DeleteFileBestEffort(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[131072];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            sha.AppendData(buffer, 0, read);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }
}
