using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GamerX.App.Abstractions;

namespace GamerX.App.Services;

public sealed class CoreConfig
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("repo_url")]
    public string RepoUrl { get; set; } = "https://huggingface.co/AtomicChat/Lumine2-GGUF";

    [JsonPropertyName("active_model_file")]
    public string? ActiveModelFile { get; set; }

    [JsonPropertyName("active_projector_file")]
    public string? ActiveProjectorFile { get; set; }

    [JsonPropertyName("kv_cache_type")]
    public string KvCacheType { get; set; } = "f16";

    [JsonPropertyName("n_ctx")]
    public int NCtx { get; set; } = 32768;

    [JsonPropertyName("n_ubatch")]
    public int NUbatch { get; set; } = 1024;

    [JsonPropertyName("gpu_layers")]
    public int GpuLayers { get; set; } = 99;

    [JsonPropertyName("temperature")]
    public float Temperature { get; set; } = 1.0f;

    [JsonPropertyName("top_p")]
    public float TopP { get; set; } = 0.95f;

    // Floating Overlay HUD preferences
    [JsonPropertyName("hud_opacity")]
    public double HudOpacity { get; set; } = 0.86;

    [JsonPropertyName("hud_scale")]
    public double HudScale { get; set; } = 1.0;

    [JsonPropertyName("hud_anchor")]
    public string HudAnchor { get; set; } = "TopLeft"; // TopLeft | TopRight | BottomLeft | BottomRight

    [JsonPropertyName("hud_offset_x")]
    public int HudOffsetX { get; set; } = 24;

    [JsonPropertyName("hud_offset_y")]
    public int HudOffsetY { get; set; } = 24;

    [JsonPropertyName("hud_show_thought")]
    public bool HudShowThought { get; set; } = true;

    [JsonPropertyName("hud_show_actions")]
    public bool HudShowActions { get; set; } = true;

    [JsonPropertyName("hud_show_mouse_radar")]
    public bool HudShowMouseRadar { get; set; } = true;

    [JsonPropertyName("hud_show_stats")]
    public bool HudShowStats { get; set; } = true;

    [JsonPropertyName("hud_bg_mode")]
    public string HudBackgroundMode { get; set; } = "Dark"; // Dark | Light | Transparent | Custom | Image

    [JsonPropertyName("hud_bg_color")]
    public string HudBackgroundColor { get; set; } = "#0B1120";

    [JsonPropertyName("hud_bg_opacity")]
    public double HudBackgroundOpacity { get; set; } = 0.90;

    [JsonPropertyName("hud_bg_image_path")]
    public string? HudBackgroundImagePath { get; set; }
}

/// <summary>
/// Human-readable, per-entity folder + JSON workspace storage under &lt;install_dir&gt;/data/:
///   data/core.json
///   data/games/&lt;id&gt;.json
///   data/tasks/&lt;id&gt;.json
///   data/keymaps/&lt;id&gt;.json
///   data/servers/&lt;id&gt;.json
/// Developers can drop, edit, or script any JSON file directly.
/// </summary>
public sealed class JsonFolderStore : IWorkspaceStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public string DataRoot { get; }
    private string CoreFile => Path.Combine(DataRoot, "core.json");
    private string GamesDir => Path.Combine(DataRoot, "games");
    private string TasksDir => Path.Combine(DataRoot, "tasks");
    private string KeymapsDir => Path.Combine(DataRoot, "keymaps");
    private string ServersDir => Path.Combine(DataRoot, "servers");

    public JsonFolderStore(string dataRoot)
    {
        DataRoot = dataRoot;
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(GamesDir);
        Directory.CreateDirectory(TasksDir);
        Directory.CreateDirectory(KeymapsDir);
        Directory.CreateDirectory(ServersDir);
    }

    public CoreConfig LoadCoreConfig()
    {
        if (File.Exists(CoreFile))
        {
            try
            {
                var cfg = JsonSerializer.Deserialize<CoreConfig>(File.ReadAllText(CoreFile), JsonOpts);
                if (cfg != null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.RepoUrl))
                        cfg.RepoUrl = "https://huggingface.co/AtomicChat/Lumine2-GGUF";
                    return cfg;
                }
            }
            catch { }
        }
        var def = new CoreConfig();
        SaveCoreConfig(def);
        return def;
    }

    public void SaveCoreConfig(CoreConfig config)
    {
        File.WriteAllText(CoreFile, JsonSerializer.Serialize(config, JsonOpts));
    }

    public List<GameProfile> LoadGames() => LoadCollection<GameProfile>(GamesDir);
    public void SaveGame(GameProfile game) => SaveItem(GamesDir, game.Id, game);
    public void DeleteGame(string id) => DeleteItem(GamesDir, id);

    public List<ActivityTask> LoadTasks()
    {
        var list = LoadCollection<ActivityTask>(TasksDir);
        if (list.Count == 0)
        {
            var stardew = new ActivityTask
            {
                Id = "preset-stardew-valley",
                Name = "星露谷物语",
                ReasoningMode = true,
                Guide = ActivityTask.StardewValleyPrompt
            };
            var sample = new ActivityTask
            {
                Id = "sample-daily-explore",
                Name = "通用动作游戏示例",
                ReasoningMode = true,
                Guide =
"""
**当前游戏的基础按键介绍**
基础移动
向前移动: W
向后移动: S
向左移动: A
向右移动: D
跳跃: Space
冲刺/闪避: Shift
交互/拾取: F
普通攻击: LB
瞄准/重击: RB

**默认目标**
沿主路径向前探索，遇到可交互宝箱或任务目标时靠近并交互；血量偏低或遇到危险区域时优先闪避，不要卡死在墙角。
"""
            };
            SaveTask(stardew);
            SaveTask(sample);
            list.Add(stardew);
            list.Add(sample);
        }
        return list;
    }

    public void SaveTask(ActivityTask task) => SaveItem(TasksDir, task.Id, task);
    public void DeleteTask(string id) => DeleteItem(TasksDir, id);

    public List<KeymapGroup> LoadKeymaps()
    {
        var list = LoadCollection<KeymapGroup>(KeymapsDir);
        if (list.Count == 0)
        {
            var sample = new KeymapGroup
            {
                Id = "default-action-keymap",
                Name = "通用动作游戏键位",
                Bindings = new List<KeyBindingEntry>
                {
                    new() { Key = "W", Action = "向前移动" },
                    new() { Key = "S", Action = "向后移动" },
                    new() { Key = "A", Action = "向左移动" },
                    new() { Key = "D", Action = "向右移动" },
                    new() { Key = "Space", Action = "跳跃" },
                    new() { Key = "Shift", Action = "冲刺/闪避" },
                    new() { Key = "F", Action = "交互/拾取" },
                    new() { Key = "LB", Action = "普通攻击" },
                    new() { Key = "RB", Action = "瞄准/重击" }
                }
            };
            SaveKeymap(sample);
            list.Add(sample);
        }
        return list;
    }

    public void SaveKeymap(KeymapGroup group) => SaveItem(KeymapsDir, group.Id, group);
    public void DeleteKeymap(string id) => DeleteItem(KeymapsDir, id);

    public List<ServerProfile> LoadServers() => LoadCollection<ServerProfile>(ServersDir);
    public void SaveServer(ServerProfile server) => SaveItem(ServersDir, server.Id, server);
    public void DeleteServer(string id) => DeleteItem(ServersDir, id);

    private static List<T> LoadCollection<T>(string dir) where T : class
    {
        var result = new List<T>();
        if (!Directory.Exists(dir)) return result;
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var item = JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonOpts);
                if (item != null) result.Add(item);
            }
            catch { }
        }
        return result;
    }

    private static void SaveItem<T>(string dir, string id, T item)
    {
        Directory.CreateDirectory(dir);
        string safeId = SanitizeFileName(id);
        string path = Path.Combine(dir, safeId + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(item, JsonOpts));
    }

    private static void DeleteItem(string dir, string id)
    {
        string safeId = SanitizeFileName(id);
        string path = Path.Combine(dir, safeId + ".json");
        if (File.Exists(path)) File.Delete(path);
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return chars.Length == 0 ? Guid.NewGuid().ToString("N") : new string(chars);
    }
}

public sealed class Lumine2PromptAssembler : IPromptAssembler
{
    public string BuildSystemPrompt(GameProfile? game, KeymapGroup? keymap, ActivityTask? task, string playerInstruction)
    {
        string gameName = game?.Name ?? "Game";
        if (task != null)
        {
            return task.BuildLumineSystemPrompt(gameName, keymap, playerInstruction);
        }
        return new ActivityTask { Name = "自由游玩", ReasoningMode = true }
            .BuildLumineSystemPrompt(gameName, keymap, playerInstruction);
    }
}
