using System.Text.Json.Serialization;

namespace GamerX.Server.Models;

public sealed class ServerConfig
{
    public string BindHost { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 17650;
    public string ApiToken { get; set; } = string.Empty;
    public string LumineModelUrl { get; set; } = "http://127.0.0.1:8000";
    public string UinputSocketPath { get; set; } = "/run/lumine-input/uinput.sock";
    public string RtspUrl { get; set; } = "rtsp://127.0.0.1:8554/game";
    public string ModelsDir { get; set; } = string.Empty;
    public string ModelRepoUrl { get; set; } = "https://huggingface.co/AtomicChat/Lumine2-GGUF";
    public string DefaultModelFile { get; set; } = "Lumine2.Q4_K_S.gguf";
    public string DefaultProjectorFile { get; set; } = "mmproj-Lumine2.gguf";
    public bool AutoBootstrap { get; set; } = true;
    public string KvCacheType { get; set; } = "f16";
    public int NCtx { get; set; } = 65536;
    public int NUbatch { get; set; } = 1024;
    public int NGpuLayers { get; set; } = 99;
    public float Temperature { get; set; } = 1.0f;
    public float TopP { get; set; } = 0.95f;
}

public sealed class ServerInfoResponse
{
    public string ServerVersion { get; set; } = "1.0.0";
    public string Platform { get; set; } = "linux-x64";
    public string Hostname { get; set; } = Environment.MachineName;
    public string GpuInfo { get; set; } = string.Empty;
    public string CoreName { get; set; } = "Lumine2";
    public string CoreVersion { get; set; } = "未检测到核心";
    public bool InferenceReady { get; set; }
    public string InferenceEndpoint { get; set; } = string.Empty;
    public string CaptureBackend { get; set; } = "gamescope-rtsp";
    public string InputBackend { get; set; } = "uinput-evdev-eis";
    public string BootstrapStatus { get; set; } = "idle";
    public string BootstrapStep { get; set; } = string.Empty;
    public string ModelRepoUrl { get; set; } = string.Empty;
    public string ModelFile { get; set; } = string.Empty;
    public string ProjectorFile { get; set; } = string.Empty;
    public int GameCount { get; set; }
    public bool SupportsHosted { get; set; } = true;
    public bool SupportsSplit { get; set; } = true;
    public string KvCacheType { get; set; } = "f16";
    public int NCtx { get; set; } = 65536;
    public int NUbatch { get; set; } = 1024;
    public int NGpuLayers { get; set; } = 99;
    public float Temperature { get; set; } = 1.0f;
    public float TopP { get; set; } = 0.95f;
}

public sealed class UpdateInferenceConfigPayload
{
    public string? KvCacheType { get; set; }
    public int? NCtx { get; set; }
    public int? NUbatch { get; set; }
    public int? NGpuLayers { get; set; }
    public float? Temperature { get; set; }
    public float? TopP { get; set; }
    public bool ReloadIfNeeded { get; set; } = true;
}

public sealed class UpdateModelConfigPayload
{
    public string? ModelRepoUrl { get; set; }
    public string? ModelFile { get; set; }
    public string? ProjectorFile { get; set; }
    public bool RestartNow { get; set; } = true;
}

public sealed class RemoteGameRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新游戏";
    public string ExecutablePath { get; set; } = string.Empty;
    public string InstallerFileName { get; set; } = string.Empty;
    public string PlayerInstruction { get; set; } = string.Empty;
    public string KeymapGroupName { get; set; } = string.Empty;
    public string TaskName { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class CreateGamePayload
{
    public string? Id { get; set; }
    public string Name { get; set; } = "新游戏";
    public string ExecutablePath { get; set; } = string.Empty;
    public string PlayerInstruction { get; set; } = string.Empty;
    public object? Keymap { get; set; }
    public object? Task { get; set; }
}

public sealed class ActionSliceDto
{
    public int Dx { get; set; }
    public int Dy { get; set; }
    public int Wheel { get; set; }
    public List<string> Keys { get; set; } = new();
}

public sealed class InferSessionRequest
{
    public string SystemPrompt { get; set; } = string.Empty;
    public bool? ReasoningMode { get; set; }
}

public sealed class InferStepRequest
{
    public string SystemPrompt { get; set; } = string.Empty;
    public string ImageBase64Jpeg { get; set; } = string.Empty;
    public string? DirectorInstruction { get; set; }
    public int MaxTokens { get; set; } = 512;
    public bool? ReasoningMode { get; set; }
}

public sealed class InferStepResponse
{
    public bool Ok { get; set; }
    public string? Thought { get; set; }
    public List<ActionSliceDto> Slices { get; set; } = new();
    public string? RawReply { get; set; }
    public double InferenceMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InferStepTiming? Timing { get; set; }
    public string? Error { get; set; }
}

public sealed class InferStepTiming
{
    public double JpegDecodeMs { get; set; }
    public double ImageResizeMs { get; set; }
    public double LockWaitMs { get; set; }
    public double ImagePrepareMs { get; set; }
    public double VisionEncodeMs { get; set; }
    public double PrefillMs { get; set; }
    public double DecodeMs { get; set; }
    public double SashMaintenanceMs { get; set; }
    public uint MtpProposals { get; set; }
    public uint MtpAccepted { get; set; }
}
