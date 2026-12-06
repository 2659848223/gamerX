using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GamerX.Server.Models;

namespace GamerX.Server.Services;

/// <summary>
/// Connects to the local Linux Lumine 2 OpenAI-compatible inference server (default http://127.0.0.1:8000)
/// and probes GPU + core version for GET /api/info.
/// </summary>
public sealed class LumineInferenceClient
{
    private readonly HttpClient _http;
    private readonly ServerStorageService _storage;
    private readonly NativeLumineEngine _native;
    private readonly object _sessionLock = new();
    private string _sessionPrompt = string.Empty;
    private bool? _sessionReasoningMode;

    public LumineInferenceClient(ServerStorageService storage, NativeLumineEngine native)
    {
        _storage = storage;
        _native = native;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public bool ResetSession() => _native.ResetSession();

    public bool SetSession(string systemPrompt, bool? reasoningMode)
    {
        lock (_sessionLock)
        {
            _sessionPrompt = systemPrompt ?? string.Empty;
            _sessionReasoningMode = reasoningMode;
        }
        return _native.SetSession(systemPrompt ?? string.Empty, reasoningMode);
    }

    public async Task<(bool Ready, string CoreName, string CoreVersion)> ProbeCoreAsync(CancellationToken ct)
    {
        // Primary: in-process embedded native llama.cpp + ACTION_GRAMMAR + MTP engine
        if (_native.IsModelLoaded)
        {
            string name = string.IsNullOrWhiteSpace(_native.LoadedModelFile)
                ? "Lumine2"
                : Path.GetFileNameWithoutExtension(_native.LoadedModelFile);
            return (true, name, $"{name} (内嵌 CUDA)");
        }

        // Secondary: external OpenAI-compatible server if explicitly running on LumineModelUrl
        string baseUrl = _storage.Config.LumineModelUrl.TrimEnd('/');
        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/v1/models", ct);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
                {
                    string id = data[0].TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "Lumine2") : "Lumine2";
                    return (true, id, $"{id} (外部在线)");
                }
                return (true, "Lumine2", "Lumine2 (外部在线)");
            }
        }
        catch { /* offline */ }

        if (Directory.Exists(_storage.Config.ModelsDir))
        {
            var gguf = Directory.GetFiles(_storage.Config.ModelsDir, "*.gguf")
                .Select(Path.GetFileName)
                .FirstOrDefault(n => n != null && !n.Contains("mmproj", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(gguf))
                return (false, Path.GetFileNameWithoutExtension(gguf), $"{Path.GetFileNameWithoutExtension(gguf)} (未加载)");
        }

        return (false, "Lumine2", "等待内嵌核心加载");
    }

    public string ProbeGpuInfo()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,memory.total --format=csv,noheader",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p == null) return "无 NVIDIA GPU";
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(1500);
            if (!string.IsNullOrWhiteSpace(output))
                return output.Split('\n')[0].Trim();
        }
        catch { /* ignore */ }
        return "Linux CPU / 未检测到 nvidia-smi";
    }

    public async Task<InferStepResponse> InferBinaryStepAsync(
        byte[] jpegBytes,
        string? directorInstruction,
        int maxTokens,
        bool? reasoningMode,
        CancellationToken ct)
    {
        string prompt;
        bool? effectiveMode;
        lock (_sessionLock)
        {
            prompt = _sessionPrompt;
            effectiveMode = reasoningMode ?? _sessionReasoningMode;
        }

        if (_native.IsModelLoaded)
        {
            try
            {
                return await Task.Run(
                    () => _native.InferJpeg(prompt, jpegBytes, directorInstruction, maxTokens, effectiveMode),
                    ct);
            }
            catch (Exception ex)
            {
                return new InferStepResponse { Ok = false, Error = $"内嵌推理异常: {ex.Message}" };
            }
        }

        return await InferStepAsync(new InferStepRequest
        {
            SystemPrompt = prompt,
            ImageBase64Jpeg = Convert.ToBase64String(jpegBytes),
            DirectorInstruction = directorInstruction,
            MaxTokens = maxTokens,
            ReasoningMode = effectiveMode
        }, ct);
    }

    public async Task<InferStepResponse> InferStepAsync(InferStepRequest req, CancellationToken ct)
    {
        string effectivePrompt;
        bool? effectiveMode;
        lock (_sessionLock)
        {
            effectivePrompt = !string.IsNullOrEmpty(req.SystemPrompt) ? req.SystemPrompt : _sessionPrompt;
            effectiveMode = req.ReasoningMode ?? _sessionReasoningMode;
        }

        if (_native.IsModelLoaded)
        {
            try
            {
                byte[] jpegBytes = Convert.FromBase64String(req.ImageBase64Jpeg);
                return await Task.Run(
                    () => _native.InferJpeg(effectivePrompt, jpegBytes, req.DirectorInstruction, req.MaxTokens, effectiveMode),
                    ct);
            }
            catch (Exception ex)
            {
                return new InferStepResponse { Ok = false, Error = $"内嵌推理异常: {ex.Message}" };
            }
        }

        var sw = Stopwatch.StartNew();
        string baseUrl = _storage.Config.LumineModelUrl.TrimEnd('/');

        try
        {
            var userContent = new List<object>
            {
                new
                {
                    type = "image_url",
                    image_url = new { url = $"data:image/jpeg;base64,{req.ImageBase64Jpeg}" }
                }
            };
            if (!string.IsNullOrWhiteSpace(req.DirectorInstruction))
            {
                userContent.Add(new { type = "text", text = req.DirectorInstruction.Trim() });
            }

            var payload = new
            {
                model = "Lumine2",
                max_tokens = Math.Clamp(req.MaxTokens, 16, 1024),
                messages = new object[]
                {
                    new { role = "system", content = req.SystemPrompt },
                    new { role = "user", content = userContent }
                }
            };

            string bodyJson = JsonSerializer.Serialize(payload);
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/chat/completions")
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            };

            using var resp = await _http.SendAsync(httpReq, ct);
            string respText = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new InferStepResponse
                {
                    Ok = false,
                    InferenceMs = sw.Elapsed.TotalMilliseconds,
                    Error = $"推理服务返回 HTTP {(int)resp.StatusCode}: {respText[..Math.Min(200, respText.Length)]}"
                };
            }

            using var doc = JsonDocument.Parse(respText);
            string reply = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? string.Empty;

            var parsed = LumineProtocolParser.Parse(reply);
            return new InferStepResponse
            {
                Ok = parsed.Ok,
                Thought = parsed.Thought,
                Slices = parsed.Slices,
                RawReply = reply,
                InferenceMs = sw.Elapsed.TotalMilliseconds,
                Error = parsed.Error
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new InferStepResponse
            {
                Ok = false,
                InferenceMs = sw.Elapsed.TotalMilliseconds,
                Error = ex.Message
            };
        }
    }

    public async Task ResetSessionAsync(CancellationToken ct)
    {
        if (_native.IsModelLoaded)
        {
            _native.ResetSession();
            return;
        }
        string baseUrl = _storage.Config.LumineModelUrl.TrimEnd('/');
        try
        {
            using var resp = await _http.PostAsync($"{baseUrl}/v1/reset", null, ct);
        }
        catch { /* optional endpoint */ }
    }
}
