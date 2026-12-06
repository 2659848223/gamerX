using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using GamerX.App.Abstractions;
using GamerX.App.Interop;

namespace GamerX.App.Services;

public sealed class RemoteServerInfo
{
    public string ServerVersion { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string GpuInfo { get; set; } = string.Empty;
    public string CoreName { get; set; } = string.Empty;
    public string CoreVersion { get; set; } = string.Empty;
    public bool InferenceReady { get; set; }
    public string CaptureBackend { get; set; } = string.Empty;
    public string InputBackend { get; set; } = string.Empty;
    public string BootstrapStatus { get; set; } = string.Empty;
    public string BootstrapStep { get; set; } = string.Empty;
    public string ModelRepoUrl { get; set; } = string.Empty;
    public string ModelFile { get; set; } = string.Empty;
    public string ProjectorFile { get; set; } = string.Empty;
    public int GameCount { get; set; }
    public bool SupportsHosted { get; set; }
    public bool SupportsSplit { get; set; }
    public string KvCacheType { get; set; } = "f16";
    public int NCtx { get; set; } = 65536;
    public int NUbatch { get; set; } = 1024;
    public int NGpuLayers { get; set; } = 99;
    public float Temperature { get; set; } = 1.0f;
    public float TopP { get; set; } = 0.95f;
}

public sealed class ServerModelFileDto
{
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public bool Active { get; set; }
    public bool Loaded { get; set; }
}

public sealed class ServerModelsListDto
{
    public List<ServerModelFileDto> Models { get; set; } = new();
    public List<ServerModelFileDto> Projectors { get; set; } = new();
    public string ActiveModelFile { get; set; } = string.Empty;
    public string ActiveProjectorFile { get; set; } = string.Empty;
    public string LoadedModelFile { get; set; } = string.Empty;
    public string LoadedProjectorFile { get; set; } = string.Empty;
}

public sealed class RemoteGameDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string InstallerFileName { get; set; } = string.Empty;
    public string PlayerInstruction { get; set; } = string.Empty;
    public string KeymapGroupName { get; set; } = string.Empty;
    public string TaskName { get; set; } = string.Empty;
}

public sealed class GamerXServerClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    public string BaseUrl { get; }
    public string Token { get; }

    public GamerXServerClient(string baseUrl, string token = "")
    {
        BaseUrl = baseUrl.TrimEnd('/');
        Token = token ?? string.Empty;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        if (!string.IsNullOrWhiteSpace(Token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    public async Task<RemoteServerInfo> GetInfoAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/api/info", ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<RemoteServerInfo>(json, JsonOpts) ?? new RemoteServerInfo();
    }

    public async Task<(string Status, string Step, bool HostedAvailable, List<string> Log)> GetBootstrapStatusAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/api/bootstrap", ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        string status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
        string step = doc.RootElement.TryGetProperty("step", out var st) ? st.GetString() ?? "" : "";
        bool hosted = doc.RootElement.TryGetProperty("hostedAvailable", out var h) && h.GetBoolean();
        var log = new List<string>();
        if (doc.RootElement.TryGetProperty("log", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
                if (item.GetString() is { } line) log.Add(line);
        }
        return (status, step, hosted, log);
    }

    public async Task<ServerModelsListDto> GetDownloadedModelsAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/api/models", ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<ServerModelsListDto>(json, JsonOpts) ?? new ServerModelsListDto();
    }

    public async Task DeleteRemoteModelAsync(string fileName, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"{BaseUrl}/api/models/{Uri.EscapeDataString(fileName)}", ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<bool> UpdateInferenceConfigAsync(
        string kvCacheType,
        int nUbatch,
        float temperature,
        float topP,
        bool reloadIfNeeded = true,
        CancellationToken ct = default,
        int? nGpuLayers = null,
        int? nCtx = null)
    {
        string body = JsonSerializer.Serialize(new
        {
            kvCacheType,
            nCtx,
            nUbatch,
            nGpuLayers,
            temperature,
            topP,
            reloadIfNeeded
        });
        using var resp = await _http.PostAsync(
            $"{BaseUrl}/api/config/inference",
            new StringContent(body, Encoding.UTF8, "application/json"),
            ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("reloading", out var r) && r.GetBoolean();
    }

    public async Task UpdateModelConfigAsync(
        string? modelRepoUrl,
        string? modelFile,
        string? projectorFile,
        bool restartNow = true,
        CancellationToken ct = default)
    {
        string body = JsonSerializer.Serialize(new
        {
            modelRepoUrl,
            modelFile,
            projectorFile,
            restartNow
        });
        using var resp = await _http.PostAsync(
            $"{BaseUrl}/api/config/model",
            new StringContent(body, Encoding.UTF8, "application/json"),
            ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<List<RemoteGameDto>> GetGamesAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/api/games", ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<List<RemoteGameDto>>(json, JsonOpts) ?? new List<RemoteGameDto>();
    }

    public async Task<RemoteGameDto> CreateOrUpdateGameAsync(
        GameProfile game,
        KeymapGroup? keymap,
        ActivityTask? task,
        CancellationToken ct = default)
    {
        var payload = new
        {
            id = game.Id,
            name = game.Name,
            executablePath = game.ExecutablePath,
            playerInstruction = game.PlayerInstruction,
            keymap,
            task
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"{BaseUrl}/api/games", content, ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<RemoteGameDto>(json, JsonOpts) ?? new RemoteGameDto { Id = game.Id, Name = game.Name };
    }

    public async Task UploadInstallerAsync(
        string gameId,
        string localFilePath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var fi = new FileInfo(localFilePath);
        if (!fi.Exists) throw new FileNotFoundException("找不到安装包文件", localFilePath);

        await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, useAsync: true);
        using var content = new ProgressStreamContent(fs, fi.Length, progress);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        string url = $"{BaseUrl}/api/games/{Uri.EscapeDataString(gameId)}/installer?filename={Uri.EscapeDataString(fi.Name)}";
        using var resp = await _http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteGameAsync(string gameId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"{BaseUrl}/api/games/{Uri.EscapeDataString(gameId)}", ct);
        if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
            resp.EnsureSuccessStatusCode();
    }

    public string BuildGameWebSocketUrl(string gameId)
    {
        string wsBase = BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + BaseUrl["https://".Length..]
            : BaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + BaseUrl["http://".Length..]
                : BaseUrl;
        string url = $"{wsBase}/ws/games/{Uri.EscapeDataString(gameId)}";
        if (!string.IsNullOrWhiteSpace(Token))
            url += $"?token={Uri.EscapeDataString(Token)}";
        return url;
    }

    private sealed class ProgressStreamContent : HttpContent
    {
        private readonly Stream _stream;
        private readonly long _total;
        private readonly IProgress<double>? _progress;

        public ProgressStreamContent(Stream stream, long total, IProgress<double>? progress)
        {
            _stream = stream;
            _total = total;
            _progress = progress;
        }

        protected override async Task SerializeToStreamAsync(Stream target, System.Net.TransportContext? context)
        {
            var buf = new byte[262144];
            long sent = 0;
            int read;
            while ((read = await _stream.ReadAsync(buf, 0, buf.Length)) > 0)
            {
                await target.WriteAsync(buf, 0, read);
                sent += read;
                if (_total > 0) _progress?.Report((double)sent / _total);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _total;
            return true;
        }
    }
}

/// <summary>
/// Live Hosted Mode session over WS /ws/games/{id}:
/// - Receives live 720p JPEG desktop frames &amp; telemetry
/// - Sends manual GUI mouse/wheel/keyboard events directly to Linux server
/// - Sends AI start/pause/resume/stop/director commands
/// </summary>
public sealed class RemoteHostedSession : IDisposable
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public event Action<byte[]>? FrameReceived;
    public event Action<int, double, string, string, int, int, int, string[]>? TelemetryReceived;
    public event Action<string>? Disconnected;

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public async Task ConnectAsync(string wsUrl, CancellationToken ct = default)
    {
        Disconnect();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ws = new ClientWebSocket();
        await _ws.ConnectAsync(new Uri(wsUrl), _cts.Token);
        _ = Task.Run(() => ReceiveLoopAsync(_ws, _cts.Token));
    }

    public void Disconnect()
    {
        try { _cts?.Cancel(); } catch { }
        try { _ws?.Abort(); _ws?.Dispose(); } catch { }
        _ws = null;
        _cts = null;
    }

    public Task SendGuiMouseMoveAsync(double normX, double normY) =>
        SendJsonAsync(new { type = "mouse_move", x = normX, y = normY });

    public Task SendGuiMouseButtonAsync(string button, bool down, double normX, double normY) =>
        SendJsonAsync(new { type = "mouse_btn", button, down, x = normX, y = normY });

    public Task SendGuiWheelAsync(int delta) =>
        SendJsonAsync(new { type = "mouse_wheel", delta });

    public Task SendGuiKeyAsync(string key, bool down) =>
        SendJsonAsync(new { type = "key", key, down });

    public Task StartAiAsync(string systemPrompt) =>
        SendJsonAsync(new { type = "ai_start", systemPrompt });

    public Task PauseAiAsync() => SendJsonAsync(new { type = "ai_pause" });
    public Task ResumeAiAsync() => SendJsonAsync(new { type = "ai_resume" });
    public Task StopAiAsync() => SendJsonAsync(new { type = "ai_stop" });
    public Task InjectDirectorAsync(string text) => SendJsonAsync(new { type = "ai_director", text });

    private async Task SendJsonAsync(object obj)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        await _sendLock.WaitAsync();
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { /* ignore transient send error */ }
        finally { _sendLock.Release(); }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[131072];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Close) break;

                if (res.MessageType == WebSocketMessageType.Binary)
                {
                    FrameReceived?.Invoke(ms.ToArray());
                }
                else if (res.MessageType == WebSocketMessageType.Text)
                {
                    ParseTelemetry(Encoding.UTF8.GetString(ms.ToArray()));
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Disconnected?.Invoke(ex.Message);
        }
    }

    private void ParseTelemetry(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var t) || t.GetString() != "telemetry") return;
            int state = root.TryGetProperty("state", out var st) ? st.GetInt32() : 0;
            double ms = root.TryGetProperty("inferenceMs", out var im) ? im.GetDouble() : 0;
            string thought = root.TryGetProperty("thought", out var th) ? (th.GetString() ?? "") : "";
            string error = root.TryGetProperty("error", out var er) ? (er.GetString() ?? "") : "";
            int dx = root.TryGetProperty("dx", out var dxEl) ? dxEl.GetInt32() : 0;
            int dy = root.TryGetProperty("dy", out var dyEl) ? dyEl.GetInt32() : 0;
            int wheel = root.TryGetProperty("wheel", out var whEl) ? whEl.GetInt32() : 0;
            var keys = new List<string>();
            if (root.TryGetProperty("keys", out var kEl) && kEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var k in kEl.EnumerateArray())
                {
                    string? ks = k.GetString();
                    if (!string.IsNullOrEmpty(ks)) keys.Add(ks);
                }
            }
            TelemetryReceived?.Invoke(state, ms, thought, error, dx, dy, wheel, keys.ToArray());
        }
        catch { /* ignore */ }
    }

    public void Dispose() => Disconnect();
}
