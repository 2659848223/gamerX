using GamerX.App.Interop;
using GamerX.App.Services;

namespace GamerX.App.Abstractions;

/// <summary>
/// Core inference &amp; control engine contract.
/// Implement this interface to plug in a custom VLA backend, remote server engine, or mock driver.
/// </summary>
public interface IGameControlEngine : IDisposable
{
    ControlState State { get; }
    bool IsModelLoaded { get; }

    EngineTelemetry GetTelemetry();
    bool TryLoadModel(string modelPath, string? mmprojPath, int nGpuLayers, int nCtx, bool flashAttn, out string error);
    bool TryLoadModel(string modelPath, string? mmprojPath, int nGpuLayers, int nCtx, bool flashAttn, out string error, string kvCacheType, int nUbatch = 1024, float temperature = 0.0f, float topP = 0.95f)
        => TryLoadModel(modelPath, mmprojPath, nGpuLayers, nCtx, flashAttn, out error);
    bool SetSampling(float temperature, float topP) => false;
    void UnloadModel();
    bool TryStartControl(string systemPrompt, out string error);
    void PauseControl();
    bool TryResumeControl(out string error);
    void StopControl();
    void EmergencyStop();
    void SetHudVisible(bool visible);
    void SetKeyMap(IReadOnlyDictionary<string, string> nameOverrides);
    void SetTargetProcess(string? processName);
    void SetReasoningMode(bool reasoningMode);
    void InjectDirector(string instruction);
    string GetLastThought();
    string GetLastError();
    ulong GetExecutedCount() => 0;
    bool TryGetPreviewBgra(byte[] outBgra, uint width, uint height, out ulong frameSeq);
}

/// <summary>
/// Prompt assembly strategy contract.
/// Replace or subclass to customize how games, keymap groups, tasks, and player instructions
/// are formatted for Lumine 2 or other VLA models.
/// </summary>
public interface IPromptAssembler
{
    string BuildSystemPrompt(GameProfile? game, KeymapGroup? keymap, ActivityTask? task, string playerInstruction);
}

/// <summary>
/// Remote model discovery and download contract.
/// Implement this interface to add ModelScope, Ollama, or private LAN model registries.
/// </summary>
public interface IModelSource
{
    Task<(List<RemoteModelEntry> Models, RemoteModelEntry? Projector)> FetchCatalogAsync(
        string repoUrl,
        CancellationToken ct = default);

    Task<LocalModelEntry> DownloadAsync(
        RemoteModelEntry model,
        RemoteModelEntry? projector,
        string targetDir,
        IProgress<DownloadProgress> progress,
        CancellationToken ct = default);
}

/// <summary>
/// Folder-based structured JSON workspace storage contract.
/// Stores data/core.json, data/games/*.json, data/tasks/*.json, data/keymaps/*.json, data/servers/*.json.
/// </summary>
public interface IWorkspaceStore
{
    string DataRoot { get; }

    CoreConfig LoadCoreConfig();
    void SaveCoreConfig(CoreConfig config);

    List<GameProfile> LoadGames();
    void SaveGame(GameProfile game);
    void DeleteGame(string id);

    List<ActivityTask> LoadTasks();
    void SaveTask(ActivityTask task);
    void DeleteTask(string id);

    List<KeymapGroup> LoadKeymaps();
    void SaveKeymap(KeymapGroup group);
    void DeleteKeymap(string id);

    List<ServerProfile> LoadServers();
    void SaveServer(ServerProfile server);
    void DeleteServer(string id);
}
