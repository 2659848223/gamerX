using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace GamerX.Server.Services;

/// <summary>
/// High-throughput 16-connection HTTP Range chunked downloader with resumable chunk bitmap,
/// per-chunk auto-retry, and real-time throughput reporting (MB/s).
/// </summary>
public sealed class ParallelFileDownloader
{
    private const int DefaultConnections = 16;
    private const long ChunkSizeBytes = 8L * 1024 * 1024; // 8 MiB per chunk
    private const int MaxRetriesPerChunk = 10;

    public static async Task DownloadFileAsync(
        string url,
        string destPath,
        string label,
        Action<string> reportStep,
        Action<string> log,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        string partPath = destPath + ".part";
        string statePath = destPath + ".chunks";

        using var handler = CreateHandlerForUrl(url);
        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("gamerXserver/1.0");

        reportStep($"{label} (探测文件大小...)");
        var (finalUrl, totalBytes, supportsRanges) = await ProbeAsync(http, url, ct);
        log($"{label}: size={totalBytes / (1024.0 * 1024.0):F1} MB, range={supportsRanges}");

        if (!supportsRanges || totalBytes <= ChunkSizeBytes)
        {
            await DownloadSingleStreamAsync(http, finalUrl, partPath, totalBytes, label, reportStep, ct);
            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(partPath, destPath);
            if (File.Exists(statePath)) File.Delete(statePath);
            return;
        }

        int totalChunks = (int)((totalBytes + ChunkSizeBytes - 1) / ChunkSizeBytes);
        byte[] doneMap = LoadOrInitChunkMap(partPath, statePath, totalBytes, totalChunks);

        long alreadyDoneBytes = 0;
        var pending = new ConcurrentQueue<int>();
        for (int i = 0; i < totalChunks; i++)
        {
            long len = GetChunkLength(i, totalBytes);
            if (doneMap[i] == 1) alreadyDoneBytes += len;
            else pending.Enqueue(i);
        }

        long bytesWrittenTotal = alreadyDoneBytes;
        long bytesDownloadedThisRun = 0;
        var stateLock = new object();

        using SafeFileHandle fileHandle = File.OpenHandle(
            partPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.Asynchronous);
        if (RandomAccess.GetLength(fileHandle) != totalBytes)
            RandomAccess.SetLength(fileHandle, totalBytes);

        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sw = Stopwatch.StartNew();
        long lastSampleBytes = 0;
        double lastSampleSec = 0;

        var progressTask = Task.Run(async () =>
        {
            while (!progressCts.IsCancellationRequested)
            {
                try { await Task.Delay(1500, progressCts.Token); }
                catch (OperationCanceledException) { break; }

                long curDone = Interlocked.Read(ref bytesWrittenTotal);
                long curRun = Interlocked.Read(ref bytesDownloadedThisRun);
                double nowSec = sw.Elapsed.TotalSeconds;
                double dt = Math.Max(0.1, nowSec - lastSampleSec);
                double mbps = (curRun - lastSampleBytes) / (1024.0 * 1024.0) / dt;
                lastSampleBytes = curRun;
                lastSampleSec = nowSec;

                int pct = totalBytes > 0 ? (int)Math.Clamp(curDone * 100L / totalBytes, 0, 100) : 0;
                long curMb = curDone / (1024 * 1024);
                long totMb = totalBytes / (1024 * 1024);
                reportStep($"{label} ({pct}% · {curMb}/{totMb} MB · {mbps:F1} MB/s)");
            }
        });

        int workers = Math.Min(DefaultConnections, Math.Max(1, pending.Count));
        var workerTasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            workerTasks[w] = Task.Run(async () =>
            {
                var buf = new byte[128 * 1024];
                while (pending.TryDequeue(out int chunkIdx))
                {
                    ct.ThrowIfCancellationRequested();
                    long chunkStart = chunkIdx * ChunkSizeBytes;
                    long chunkLen = GetChunkLength(chunkIdx, totalBytes);
                    long chunkEnd = chunkStart + chunkLen - 1;

                    Exception? lastEx = null;
                    bool ok = false;
                    for (int attempt = 1; attempt <= MaxRetriesPerChunk; attempt++)
                    {
                        long writtenInAttempt = 0;
                        try
                        {
                            using var req = new HttpRequestMessage(HttpMethod.Get, finalUrl);
                            req.Headers.Range = new RangeHeaderValue(chunkStart, chunkEnd);
                            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                            resp.EnsureSuccessStatusCode();

                            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                            long offset = chunkStart;
                            long remaining = chunkLen;
                            while (remaining > 0)
                            {
                                int toRead = (int)Math.Min(buf.Length, remaining);
                                int n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct);
                                if (n <= 0)
                                    throw new IOException($"Unexpected EOF in chunk {chunkIdx} ({remaining} bytes remaining)");

                                await RandomAccess.WriteAsync(fileHandle, buf.AsMemory(0, n), offset, ct);
                                offset += n;
                                remaining -= n;
                                writtenInAttempt += n;
                                Interlocked.Add(ref bytesWrittenTotal, n);
                                Interlocked.Add(ref bytesDownloadedThisRun, n);
                            }

                            lock (stateLock)
                            {
                                doneMap[chunkIdx] = 1;
                                File.WriteAllBytes(statePath, doneMap);
                            }
                            ok = true;
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            // Roll back partial progress counted for this failed attempt
                            if (writtenInAttempt > 0)
                                Interlocked.Add(ref bytesWrittenTotal, -writtenInAttempt);
                            lastEx = ex;
                            if (attempt < MaxRetriesPerChunk)
                            {
                                // Re-resolve URL in case signed CDN link expired
                                try
                                {
                                    var (refreshed, _, _) = await ProbeAsync(http, url, ct);
                                    finalUrl = refreshed;
                                }
                                catch { }
                                await Task.Delay(Math.Min(5000, attempt * 600), ct);
                            }
                        }
                    }

                    if (!ok)
                        throw new IOException($"分片 {chunkIdx}/{totalChunks} 下载失败: {lastEx?.Message}", lastEx);
                }
            }, ct);
        }

        try
        {
            await Task.WhenAll(workerTasks);
        }
        finally
        {
            progressCts.Cancel();
            try { await progressTask; } catch { }
            fileHandle.Dispose();
        }

        // Verify all chunks completed
        if (doneMap.Any(b => b != 1))
            throw new IOException("文件分片校验不完整，请重试下载。");

        if (File.Exists(destPath)) File.Delete(destPath);
        File.Move(partPath, destPath);
        if (File.Exists(statePath)) File.Delete(statePath);

        double avgMbps = sw.Elapsed.TotalSeconds > 0.1
            ? (bytesDownloadedThisRun / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
            : 0;
        reportStep($"{label} (100% · {totalBytes / (1024 * 1024)} MB · 均速 {avgMbps:F1} MB/s)");
    }

    private static async Task<(string FinalUrl, long TotalBytes, bool SupportsRanges)> ProbeAsync(
        HttpClient http,
        string url,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(0, 0);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
        if (resp.StatusCode == HttpStatusCode.PartialContent &&
            resp.Content.Headers.ContentRange?.Length is long crLen && crLen > 0)
        {
            return (finalUrl, crLen, true);
        }

        long len = resp.Content.Headers.ContentLength ?? 0;
        bool acceptRanges = resp.Headers.AcceptRanges.Any(r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
        return (finalUrl, len, acceptRanges && len > 0);
    }

    private static async Task DownloadSingleStreamAsync(
        HttpClient http,
        string url,
        string partPath,
        long totalBytes,
        string label,
        Action<string> reportStep,
        CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        if (totalBytes <= 0) totalBytes = resp.Content.Headers.ContentLength ?? 0;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(partPath);
        var buf = new byte[128 * 1024];
        long done = 0;
        var sw = Stopwatch.StartNew();
        double lastRep = 0;
        while (true)
        {
            int n = await src.ReadAsync(buf, ct);
            if (n <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (sw.Elapsed.TotalSeconds - lastRep >= 1.5)
            {
                lastRep = sw.Elapsed.TotalSeconds;
                double mbps = done / (1024.0 * 1024.0) / Math.Max(0.1, sw.Elapsed.TotalSeconds);
                int pct = totalBytes > 0 ? (int)Math.Clamp(done * 100L / totalBytes, 0, 100) : 0;
                reportStep($"{label} ({pct}% · {done / (1024 * 1024)}/{totalBytes / (1024 * 1024)} MB · {mbps:F1} MB/s)");
            }
        }
    }

    private static long GetChunkLength(int chunkIdx, long totalBytes)
    {
        long start = chunkIdx * ChunkSizeBytes;
        return Math.Min(ChunkSizeBytes, totalBytes - start);
    }

    private static byte[] LoadOrInitChunkMap(string partPath, string statePath, long totalBytes, int totalChunks)
    {
        if (File.Exists(partPath) && File.Exists(statePath))
        {
            try
            {
                var fi = new FileInfo(partPath);
                byte[] existing = File.ReadAllBytes(statePath);
                if (fi.Length == totalBytes && existing.Length == totalChunks)
                    return existing;
            }
            catch { }
        }
        return new byte[totalChunks];
    }

    private static SocketsHttpHandler CreateHandlerForUrl(string url)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = DefaultConnections + 4,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true
        };

        // Direct domestic mirrors should bypass slow shared academic proxies for full datacenter speed
        bool isDomesticMirror = false;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string h = uri.Host.ToLowerInvariant();
            isDomesticMirror = h.EndsWith("hf-mirror.com") || h.EndsWith("modelscope.cn") ||
                               h.EndsWith("gitee.com") || h == "localhost" || h == "127.0.0.1";
        }

        if (isDomesticMirror)
        {
            handler.UseProxy = false;
            return handler;
        }

        // For overseas hosts (e.g. huggingface.co), respect env proxy or AutoDL /etc/network_turbo if present
        string? proxyUrl = Environment.GetEnvironmentVariable("https_proxy")
            ?? Environment.GetEnvironmentVariable("HTTPS_PROXY")
            ?? Environment.GetEnvironmentVariable("http_proxy")
            ?? ReadAutoDlTurboProxy();

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            handler.Proxy = new WebProxy(proxyUrl);
            handler.UseProxy = true;
        }
        return handler;
    }

    private static string? ReadAutoDlTurboProxy()
    {
        const string turboPath = "/etc/network_turbo";
        if (!File.Exists(turboPath)) return null;
        try
        {
            string text = File.ReadAllText(turboPath);
            var m = Regex.Match(text, @"https_proxy\s*=\s*['""]?(https?://[^\s'""]+)", RegexOptions.IgnoreCase);
            if (!m.Success)
                m = Regex.Match(text, @"http_proxy\s*=\s*['""]?(https?://[^\s'""]+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }
}
