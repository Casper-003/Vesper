using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed record ModelDownloadProgress(
    long DownloadedBytes,
    long TotalBytes,
    string MirrorHost);

internal sealed class SeparationModelDownloader : IDisposable
{
    private readonly string modelsDir;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly ConcurrentDictionary<string, string> verifiedSessionHashes = new(StringComparer.OrdinalIgnoreCase);

    public string ModelsDirectory => modelsDir;

    public SeparationModelDownloader(string? modelsDirectory = null, HttpClient? httpClient = null)
    {
        modelsDir = Path.GetFullPath(modelsDirectory ?? AppStoragePaths.GetFixedModelsDirectory());
        ownsHttp = httpClient is null;
        http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        if (ownsHttp)
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Vesper-KTV/1.0 (+https://github.com/Casper-003/Vesper)");
    }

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
                if (verifiedSessionHashes.TryGetValue(targetPath, out string? cachedHash)
                    && string.Equals(cachedHash, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return targetPath;
                }

                string existingSha = await ComputeSha256Async(targetPath, ct).ConfigureAwait(false);
                if (string.Equals(existingSha, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    verifiedSessionHashes[targetPath] = existingSha;
                    return targetPath;
                }
            }

            // Corrupted or mismatched weight file: remove before re-downloading.
            try { File.Delete(targetPath); }
            catch (IOException) { }
            verifiedSessionHashes.TryRemove(targetPath, out _);
        }

        string tempPath = targetPath + ".part";
        Exception? lastError = null;

        foreach (string host in SeparationModelCatalog.MirrorBaseUrls)
        {
            string url = $"{host}/{spec.HuggingFacePath}";
            try
            {
                long existingLen = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;
                if (existingLen > spec.ExpectedBytes)
                {
                    File.Delete(tempPath);
                    existingLen = 0;
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (existingLen > 0)
                    req.Headers.Range = new RangeHeaderValue(existingLen, null);

                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    File.Delete(tempPath);
                    existingLen = 0;
                    using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                    using var retryResp = await http.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    retryResp.EnsureSuccessStatusCode();
                    await DownloadStreamToPartAsync(retryResp, tempPath, append: false, 0, spec.ExpectedBytes, host, progress, ct).ConfigureAwait(false);
                }
                else
                {
                    resp.EnsureSuccessStatusCode();
                    bool isPartial = resp.StatusCode == HttpStatusCode.PartialContent;
                    long totalBytes = isPartial
                        ? (resp.Content.Headers.ContentLength ?? (spec.ExpectedBytes - existingLen)) + existingLen
                        : (resp.Content.Headers.ContentLength ?? spec.ExpectedBytes);
                    await DownloadStreamToPartAsync(resp, tempPath, append: isPartial, isPartial ? existingLen : 0, totalBytes, host, progress, ct).ConfigureAwait(false);
                }

                var partInfo = new FileInfo(tempPath);
                if (partInfo.Length != spec.ExpectedBytes)
                    throw new InvalidDataException($"下载模型大小不匹配（实际 {partInfo.Length} 字节，预期 {spec.ExpectedBytes} 字节）。");

                string sha = await ComputeSha256Async(tempPath, ct).ConfigureAwait(false);
                if (!string.Equals(sha, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tempPath);
                    throw new InvalidDataException($"模型 SHA-256 校验失败（{sha}）。");
                }

                File.Move(tempPath, targetPath, overwrite: true);
                verifiedSessionHashes[targetPath] = sha;
                return targetPath;
            }
            catch (OperationCanceledException)
            {
                throw; // Keep .part for resume on next request.
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            $"无法下载模型 {spec.FileName}（{lastError?.Message}）。可检查网络后重试，或手动放置校验通过的权重至 {modelsDir}。",
            lastError);
    }

    private static async Task DownloadStreamToPartAsync(
        HttpResponseMessage resp,
        string tempPath,
        bool append,
        long initialBytes,
        long totalBytes,
        string host,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(
            tempPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65536,
            useAsync: true);

        byte[] buffer = new byte[65536];
        long downloaded = initialBytes;
        long lastReportTick = Environment.TickCount64;
        string shortHost = host.Replace("https://", "", StringComparison.OrdinalIgnoreCase);

        progress?.Report(new ModelDownloadProgress(downloaded, totalBytes, shortHost));

        int read;
        while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;

            long now = Environment.TickCount64;
            if (now - lastReportTick >= 150)
            {
                lastReportTick = now;
                progress?.Report(new ModelDownloadProgress(downloaded, totalBytes, shortHost));
            }
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
        progress?.Report(new ModelDownloadProgress(downloaded, totalBytes, shortHost));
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
