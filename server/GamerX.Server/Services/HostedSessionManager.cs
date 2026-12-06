using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GamerX.Server.Models;

namespace GamerX.Server.Services;

/// <summary>
/// Manages Hosted Mode WebSocket sessions (/ws/games/{id}):
/// - Streams live 720p JPEG desktop frames to client
/// - Forwards manual GUI mouse/keyboard events directly to Linux display
/// - Runs 5 Hz AI observe + 30 Hz playback loop with 100ms handoff grace when AI is started
/// </summary>
public sealed class HostedSessionManager
{
    private readonly LinuxDisplayAndInput _io;
    private readonly LumineInferenceClient _infer;

    private readonly object _stateLock = new();
    private volatile int _controlState; // 0=Idle, 1=Running, 2=Paused
    private string _systemPrompt = string.Empty;
    private string _pendingDirector = string.Empty;
    private string _lastThought = string.Empty;
    private string _lastError = string.Empty;
    private double _lastInferenceMs;
    private ActionSliceDto _lastSlice = new();
    private List<ActionSliceDto>? _activeSlices;
    private long _activeChunkSeq;
    private CancellationTokenSource? _aiCts;

    public HostedSessionManager(LinuxDisplayAndInput io, LumineInferenceClient infer)
    {
        _io = io;
        _infer = infer;
    }

    public async Task HandleWebSocketAsync(string gameId, WebSocket ws, CancellationToken ct)
    {
        _io.EnsureCaptureStarted();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sendLock = new SemaphoreSlim(1, 1);

        async Task SendJsonAsync(object payload)
        {
            if (ws.State != WebSocketState.Open) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            await sendLock.WaitAsync(linkedCts.Token);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, linkedCts.Token);
            }
            finally { sendLock.Release(); }
        }

        // Background task: push live JPEG frames + telemetry at ~10 Hz
        var pushTask = Task.Run(async () =>
        {
            long sentFrameSeq = -1;
            while (!linkedCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                try
                {
                    var (jpeg, seq) = _io.GetLatestFrame();
                    if (jpeg != null && seq != sentFrameSeq)
                    {
                        sentFrameSeq = seq;
                        await sendLock.WaitAsync(linkedCts.Token);
                        try
                        {
                            if (ws.State == WebSocketState.Open)
                                await ws.SendAsync(jpeg, WebSocketMessageType.Binary, true, linkedCts.Token);
                        }
                        finally { sendLock.Release(); }
                    }

                    object tel;
                    lock (_stateLock)
                    {
                        tel = new
                        {
                            type = "telemetry",
                            state = _controlState,
                            inferenceMs = _lastInferenceMs,
                            thought = _lastThought,
                            error = _lastError,
                            dx = _lastSlice.Dx,
                            dy = _lastSlice.Dy,
                            wheel = _lastSlice.Wheel,
                            keys = _lastSlice.Keys
                        };
                    }
                    await SendJsonAsync(tel);
                    await Task.Delay(100, linkedCts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch { break; }
            }
        }, linkedCts.Token);

        // Receive loop: handle manual GUI events and AI control commands
        var recvBuf = new byte[65536];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(recvBuf, ct);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(recvBuf, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) continue;

                string msg = Encoding.UTF8.GetString(ms.ToArray());
                await HandleClientMessageAsync(msg, ct);
            }
        }
        catch { /* disconnect */ }
        finally
        {
            linkedCts.Cancel();
            try { await pushTask; } catch { }
            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None); } catch { }
            }
        }
    }

    private async Task HandleClientMessageAsync(string json, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out var typeEl)) return;
            string type = typeEl.GetString() ?? string.Empty;

            switch (type)
            {
                case "mouse_move":
                    _io.InjectGuiMouseMove(doc.RootElement.GetProperty("x").GetDouble(), doc.RootElement.GetProperty("y").GetDouble());
                    break;
                case "mouse_btn":
                    _io.InjectGuiMouseButton(
                        doc.RootElement.GetProperty("button").GetString() ?? "LB",
                        doc.RootElement.GetProperty("down").GetBoolean(),
                        doc.RootElement.GetProperty("x").GetDouble(),
                        doc.RootElement.GetProperty("y").GetDouble());
                    break;
                case "mouse_wheel":
                    _io.InjectGuiWheel(doc.RootElement.GetProperty("delta").GetInt32());
                    break;
                case "key":
                    _io.InjectGuiKey(doc.RootElement.GetProperty("key").GetString() ?? string.Empty, doc.RootElement.GetProperty("down").GetBoolean());
                    break;
                case "ai_start":
                    StartAi(doc.RootElement.TryGetProperty("systemPrompt", out var sp) ? (sp.GetString() ?? string.Empty) : string.Empty);
                    break;
                case "ai_pause":
                    PauseAi();
                    break;
                case "ai_resume":
                    ResumeAi();
                    break;
                case "ai_stop":
                    await StopAiAsync();
                    break;
                case "ai_director":
                    lock (_stateLock)
                    {
                        _pendingDirector = doc.RootElement.TryGetProperty("text", out var txt) ? (txt.GetString() ?? string.Empty) : string.Empty;
                    }
                    break;
            }
        }
        catch { /* ignore malformed ws frame */ }
    }

    private void StartAi(string systemPrompt)
    {
        StopAiWorkers();
        lock (_stateLock)
        {
            _systemPrompt = systemPrompt;
            _lastThought = string.Empty;
            _lastError = string.Empty;
            _lastSlice = new ActionSliceDto();
            _controlState = 1;
        }
        _aiCts = new CancellationTokenSource();
        var token = _aiCts.Token;
        _ = Task.Run(() => ObserveLoopAsync(token), token);
        _ = Task.Run(() => PlaybackLoopAsync(token), token);
    }

    private void PauseAi()
    {
        if (_controlState != 1) return;
        _controlState = 2;
        StopAiWorkers();
        _io.ReleaseAllKeys();
    }

    private void ResumeAi()
    {
        if (_controlState != 2) return;
        _controlState = 1;
        _aiCts = new CancellationTokenSource();
        var token = _aiCts.Token;
        _ = Task.Run(() => ObserveLoopAsync(token), token);
        _ = Task.Run(() => PlaybackLoopAsync(token), token);
    }

    private async Task StopAiAsync()
    {
        _controlState = 0;
        StopAiWorkers();
        _io.ReleaseAllKeys();
        await _infer.ResetSessionAsync(CancellationToken.None);
        lock (_stateLock)
        {
            _lastThought = string.Empty;
            _lastError = string.Empty;
            _lastSlice = new ActionSliceDto();
            _activeSlices = null;
            _lastInferenceMs = 0;
        }
    }

    private void StopAiWorkers()
    {
        try { _aiCts?.Cancel(); } catch { }
        _aiCts = null;
    }

    private async Task ObserveLoopAsync(CancellationToken ct)
    {
        int consecutiveErrors = 0;
        while (!ct.IsCancellationRequested && _controlState == 1)
        {
            var (jpeg, _) = _io.GetLatestFrame();
            if (jpeg == null || jpeg.Length == 0)
            {
                await Task.Delay(100, ct);
                continue;
            }

            string prompt, director;
            lock (_stateLock)
            {
                prompt = _systemPrompt;
                director = _pendingDirector;
                _pendingDirector = string.Empty;
            }

            var res = await _infer.InferStepAsync(new InferStepRequest
            {
                SystemPrompt = prompt,
                ImageBase64Jpeg = Convert.ToBase64String(jpeg),
                DirectorInstruction = string.IsNullOrWhiteSpace(director) ? null : director
            }, ct);

            if (ct.IsCancellationRequested || _controlState != 1) break;

            lock (_stateLock)
            {
                _lastInferenceMs = res.InferenceMs;
                if (res.Ok)
                {
                    consecutiveErrors = 0;
                    _activeSlices = res.Slices;
                    _activeChunkSeq++;
                    if (!string.IsNullOrWhiteSpace(res.Thought)) _lastThought = res.Thought;
                }
                else
                {
                    consecutiveErrors++;
                    _lastError = res.Error ?? "推理失败";
                }
            }

            if (consecutiveErrors >= 5)
            {
                consecutiveErrors = 0;
                await _infer.ResetSessionAsync(ct);
            }

            await Task.Delay(50, ct);
        }
    }

    private async Task PlaybackLoopAsync(CancellationToken ct)
    {
        long seenSeq = 0;
        int sliceIdx = 6;
        List<ActionSliceDto>? localSlices = null;
        bool holding = false;
        DateTime batchFinishedAt = DateTime.UtcNow;

        while (!ct.IsCancellationRequested && _controlState == 1)
        {
            lock (_stateLock)
            {
                if (_activeChunkSeq != seenSeq && _activeSlices != null)
                {
                    seenSeq = _activeChunkSeq;
                    localSlices = _activeSlices;
                    sliceIdx = 0;
                    holding = false;
                }
            }

            if (localSlices != null && sliceIdx < localSlices.Count)
            {
                var slice = localSlices[sliceIdx++];
                _io.ApplyActionSlice(slice);
                lock (_stateLock) { _lastSlice = slice; }
                if (sliceIdx >= localSlices.Count)
                {
                    holding = true;
                    batchFinishedAt = DateTime.UtcNow;
                }
            }
            else if (holding && (DateTime.UtcNow - batchFinishedAt).TotalMilliseconds >= 100)
            {
                _io.ReleaseAllKeys();
                holding = false;
                lock (_stateLock) { _lastSlice = new ActionSliceDto(); }
            }

            await Task.Delay(33, ct);
        }

        _io.ReleaseAllKeys();
    }
}
