using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using GamerX.App.Abstractions;

namespace GamerX.App.Services;

public sealed record RemoteModelEntry(
    string FileName,
    long SizeBytes,
    string? Sha256,
    string DownloadUrl,
    bool IsProjector)
{
    public string SizeText => $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GiB";
    public string QuantLabel
    {
        get
        {
            var stem = Path.GetFileNameWithoutExtension(FileName);
            int dash = stem.IndexOf('-');
            return dash >= 0 && dash + 1 < stem.Length ? stem[(dash + 1)..] : stem;
        }
    }
    public override string ToString() => $"{QuantLabel,-12}  ·  {SizeText,9}  ·  {FileName}";
}

public sealed record LocalModelEntry(
    string FileName,
    string FullPath,
    long SizeBytes,
    string? PairedMmprojPath)
{
    public string SizeText => $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GiB";
    public bool HasProjector => !string.IsNullOrEmpty(PairedMmprojPath) && File.Exists(PairedMmprojPath);
    public string DisplayName => Path.GetFileNameWithoutExtension(FileName);
    public override string ToString() =>
        $"{DisplayName}  ({SizeText} · {(HasProjector ? "mmproj 就绪" : "缺少 mmproj")})";
}

public sealed record DownloadProgress(string FileName, long BytesDone, long TotalBytes, string Stage);

public enum ServerConnectionType
{
    GamerXServer = 0,
    Ssh = 1,
    Cloudflare = 2
}

public sealed class ServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新服务器";
    public ServerConnectionType ConnectionType { get; set; } = ServerConnectionType.GamerXServer;
    public string Url { get; set; } = string.Empty; // Native gamerXserver URL or Cloudflare Tunnel URL
    public string Token { get; set; } = string.Empty;

    // SSH fields (when ConnectionType == Ssh)
    public string SshHost { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public string SshUser { get; set; } = "root";
    public string SshPassword { get; set; } = string.Empty;
    public string SshKeyPath { get; set; } = string.Empty;
    public int RemoteServerPort { get; set; } = 17650;

    // Server-side inference quantization selection (synced to gamerXserver)
    public string ModelRepoUrl { get; set; } = "https://huggingface.co/AtomicChat/Lumine2-GGUF";
    public string ModelFile { get; set; } = "Lumine2.Q4_K_S.gguf";
    public string ProjectorFile { get; set; } = "mmproj-Lumine2.gguf";
    public string KvCacheType { get; set; } = "f16";
    public int NCtx { get; set; } = 65536;
    public int NUbatch { get; set; } = 1024;
    public int GpuLayers { get; set; } = 99;
    public float Temperature { get; set; } = 1.0f;
    public float TopP { get; set; } = 0.95f;

    // Cached remote status populated after connecting
    public string CoreVersion { get; set; } = string.Empty;
    public string GpuInfo { get; set; } = string.Empty;
    public string ServerVersion { get; set; } = string.Empty;
    public int SyncedGameCount { get; set; }

    public string ConnectionTypeLabel => ConnectionType switch
    {
        ServerConnectionType.Ssh => "SSH",
        ServerConnectionType.Cloudflare => "Cloudflare",
        _ => "gamerXserver"
    };

    public string DisplayEndpoint => ConnectionType == ServerConnectionType.Ssh
        ? $"{SshUser}@{SshHost}:{SshPort}"
        : Url;

    public override string ToString() => string.IsNullOrWhiteSpace(DisplayEndpoint) ? Name : $"{Name} ({DisplayEndpoint})";
}

public sealed record UnifiedModelOption(
    string FileName,
    string DisplayName,
    long SizeBytes,
    LocalModelEntry? Local,
    RemoteModelEntry? Remote)
{
    public bool IsDownloaded => Local != null;
    public string SizeText => $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GiB";
    public override string ToString() =>
        IsDownloaded
            ? $"✓  {DisplayName}  ({SizeText} · 已下载)"
            : $"↓  {DisplayName}  ({SizeText} · 未下载)";
}

public sealed record ServerModelOption(
    string FileName,
    long SizeBytes,
    bool IsDownloaded,
    bool IsActive,
    bool IsLoaded)
{
    public string SizeText => SizeBytes > 0 ? $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GiB" : string.Empty;
    public override string ToString()
    {
        string size = string.IsNullOrEmpty(SizeText) ? string.Empty : $"{SizeText} · ";
        if (IsDownloaded)
        {
            string tag = IsLoaded ? "已下载 · 运行中" : (IsActive ? "已下载 · 已启用" : "已下载");
            return $"✓  {FileName}  ({size}{tag})";
        }
        return $"↓  {FileName}  ({size}未下载)";
    }
}

public sealed class AppSettings
{
    public string RepoUrl { get; set; } = "https://huggingface.co/AtomicChat/Lumine2-GGUF";
    public string? ActiveModelFile { get; set; }
    public string? ActiveGameId { get; set; }
    public string? ActiveTaskId { get; set; }
    public List<ServerProfile> Servers { get; set; } = new();
    public List<KeymapGroup> KeymapGroups { get; set; } = new();
}

public sealed class ModelLibraryService : IModelSource
{
    private static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly IWorkspaceStore _store;
    public string ModelDir { get; }
    public CoreConfig Core { get; private set; }

    public ModelLibraryService(string installModelDir, IWorkspaceStore store)
    {
        ModelDir = installModelDir;
        Directory.CreateDirectory(ModelDir);
        _store = store;
        Core = _store.LoadCoreConfig();
    }

    public void SaveCore() => _store.SaveCoreConfig(Core);

    public Task<(List<RemoteModelEntry> Models, RemoteModelEntry? Projector)> FetchCatalogAsync(
        string repoUrl,
        CancellationToken ct = default) => FetchRemoteCatalogAsync(repoUrl, ct);

    public async Task<LocalModelEntry> DownloadAsync(
        RemoteModelEntry model,
        RemoteModelEntry? projector,
        string targetDir,
        IProgress<DownloadProgress> progress,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(targetDir);
        string modelPath = await DownloadVerifiedFileAsync(model, targetDir, progress, ct);
        string? projPath = null;
        if (projector != null)
        {
            projPath = await DownloadVerifiedFileAsync(projector, targetDir, progress, ct);
        }
        Core.ActiveModelFile = model.FileName;
        SaveCore();
        return new LocalModelEntry(model.FileName, modelPath, new FileInfo(modelPath).Length, projPath);
    }

    public List<LocalModelEntry> ScanLocalProjectors()
    {
        var list = new List<LocalModelEntry>();
        if (!Directory.Exists(ModelDir)) return list;

        foreach (var file in Directory.GetFiles(ModelDir, "*.gguf", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            if (!name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)) continue;
            var fi = new FileInfo(file);
            list.Add(new LocalModelEntry(name, file, fi.Length, null));
        }
        return list;
    }

    public List<LocalModelEntry> ScanLocalModels()
    {
        var list = new List<LocalModelEntry>();
        if (!Directory.Exists(ModelDir)) return list;

        var allGguf = Directory.GetFiles(ModelDir, "*.gguf", SearchOption.TopDirectoryOnly);
        string? projector = null;
        if (!string.IsNullOrWhiteSpace(Core.ActiveProjectorFile))
        {
            string preferredPath = Path.Combine(ModelDir, Core.ActiveProjectorFile);
            if (File.Exists(preferredPath)) projector = preferredPath;
        }
        projector ??= allGguf.FirstOrDefault(f =>
            Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase));

        foreach (var file in allGguf.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            if (name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)) continue;
            var fi = new FileInfo(file);
            list.Add(new LocalModelEntry(name, file, fi.Length, projector));
        }
        return list;
    }

    private static (string Origin, string RepoId) ParseRepoUrl(string input)
    {
        string raw = input.Trim().TrimEnd('/');
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return ("https://huggingface.co", raw.Trim('/'));
        }
        var uri = new Uri(raw);
        string origin = $"{uri.Scheme}://{uri.Authority}";
        string path = uri.AbsolutePath.Trim('/');
        // Strip optional /tree/main etc. if user pasted a tree URL
        int treeIdx = path.IndexOf("/tree/", StringComparison.OrdinalIgnoreCase);
        if (treeIdx > 0) path = path[..treeIdx];
        return (origin, path);
    }

    public async Task<(List<RemoteModelEntry> Models, RemoteModelEntry? Projector)> FetchRemoteCatalogAsync(
        string repoUrl,
        CancellationToken ct = default)
    {
        var (models, projectors) = await FetchRemoteCatalogAllAsync(repoUrl, ct);
        return (models, projectors.FirstOrDefault());
    }

    public async Task<(List<RemoteModelEntry> Models, List<RemoteModelEntry> Projectors)> FetchRemoteCatalogAllAsync(
        string repoUrl,
        CancellationToken ct = default)
    {
        var (origin, repoId) = ParseRepoUrl(repoUrl);
        if (string.IsNullOrWhiteSpace(repoId) || !repoId.Contains('/'))
            throw new FormatException("仓库地址格式无效，例如 https://huggingface.co/AtomicChat/Lumine2-GGUF");

        string apiUrl = $"{origin}/api/models/{repoId}/tree/main";
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.UserAgent.ParseAdd("gamerX-native/0.2");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        using var resp = await Client.SendAsync(req, timeoutCts.Token);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);

        var models = new List<RemoteModelEntry>();
        var projectors = new List<RemoteModelEntry>();

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("path", out var pathProp)) continue;
            string path = pathProp.GetString() ?? string.Empty;
            if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;

            long size = item.TryGetProperty("size", out var szProp) ? szProp.GetInt64() : 0;
            string? sha256 = null;
            if (item.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object &&
                lfs.TryGetProperty("oid", out var oidProp))
            {
                sha256 = oidProp.GetString();
            }

            string url = $"{origin}/{repoId}/resolve/main/{Uri.EscapeDataString(path)}";
            bool isProj = path.Contains("mmproj", StringComparison.OrdinalIgnoreCase);
            var entry = new RemoteModelEntry(path, size, sha256, url, isProj);

            if (isProj) projectors.Add(entry);
            else models.Add(entry);
        }

        models.Sort((a, b) => a.SizeBytes.CompareTo(b.SizeBytes));
        projectors.Sort((a, b) => a.SizeBytes.CompareTo(b.SizeBytes));
        return (models, projectors);
    }

    public Task<LocalModelEntry> DownloadModelWithProjectorAsync(
        RemoteModelEntry model,
        RemoteModelEntry? projector,
        IProgress<DownloadProgress> progress,
        CancellationToken ct) => DownloadAsync(model, projector, ModelDir, progress, ct);

    public async Task<LocalModelEntry> DownloadProjectorAsync(
        RemoteModelEntry projector,
        IProgress<DownloadProgress> progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ModelDir);
        string path = await DownloadVerifiedFileAsync(projector, ModelDir, progress, ct);
        Core.ActiveProjectorFile = projector.FileName;
        SaveCore();
        return new LocalModelEntry(projector.FileName, path, new FileInfo(path).Length, null);
    }

    public void DeleteLocalModel(LocalModelEntry entry)
    {
        if (File.Exists(entry.FullPath))
        {
            File.Delete(entry.FullPath);
        }
        if (string.Equals(Core.ActiveModelFile, entry.FileName, StringComparison.OrdinalIgnoreCase))
        {
            Core.ActiveModelFile = null;
            SaveCore();
        }
        if (string.Equals(Core.ActiveProjectorFile, entry.FileName, StringComparison.OrdinalIgnoreCase))
        {
            Core.ActiveProjectorFile = null;
            SaveCore();
        }
    }

    private static async Task<string> DownloadVerifiedFileAsync(
        RemoteModelEntry asset,
        string targetDir,
        IProgress<DownloadProgress> progress,
        CancellationToken ct)
    {
        string dest = Path.Combine(targetDir, asset.FileName);
        if (File.Exists(dest) && (asset.SizeBytes <= 0 || new FileInfo(dest).Length == asset.SizeBytes))
        {
            if (string.IsNullOrEmpty(asset.Sha256) || await VerifySha256Async(dest, asset.Sha256, ct))
            {
                progress.Report(new DownloadProgress(asset.FileName, asset.SizeBytes, asset.SizeBytes, "已就绪"));
                return dest;
            }
        }

        string part = dest + ".part";
        long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (asset.SizeBytes > 0 && existing > asset.SizeBytes)
        {
            File.Delete(part);
            existing = 0;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
        if (existing > 0)
        {
            req.Headers.Range = new RangeHeaderValue(existing, null);
        }

        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        bool append = existing > 0 && resp.StatusCode == System.Net.HttpStatusCode.PartialContent;
        long total = asset.SizeBytes > 0
            ? asset.SizeBytes
            : (resp.Content.Headers.ContentLength ?? 0) + (append ? existing : 0);
        long downloaded = append ? existing : 0;

        await using (var remote = await resp.Content.ReadAsStreamAsync(ct))
        await using (var local = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
        {
            var buf = new byte[1024 * 1024];
            var lastReport = DateTime.UtcNow;
            while (true)
            {
                int read = await remote.ReadAsync(buf, ct);
                if (read <= 0) break;
                await local.WriteAsync(buf.AsMemory(0, read), ct);
                downloaded += read;
                var now = DateTime.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= 150 || (total > 0 && downloaded >= total))
                {
                    progress.Report(new DownloadProgress(asset.FileName, downloaded, total, "下载中"));
                    lastReport = now;
                }
            }
        }

        if (!string.IsNullOrEmpty(asset.Sha256))
        {
            progress.Report(new DownloadProgress(asset.FileName, downloaded, total, "SHA-256 校验中..."));
            if (!await VerifySha256Async(part, asset.Sha256, ct))
            {
                File.Delete(part);
                throw new InvalidOperationException($"{asset.FileName} 校验失败，已清理损坏临时文件，请重试。");
            }
        }

        File.Move(part, dest, overwrite: true);
        progress.Report(new DownloadProgress(asset.FileName, total, total, "完成"));
        return dest;
    }

    private static async Task<bool> VerifySha256Async(string path, string expectedHex, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return string.Equals(Convert.ToHexString(hash), expectedHex, StringComparison.OrdinalIgnoreCase);
    }
}
