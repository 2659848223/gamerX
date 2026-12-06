using System.Text.Json;
using GamerX.Server.Models;

namespace GamerX.Server.Services;

public sealed class ServerStorageService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string RootDir { get; }
    public string DataDir { get; }
    public string GamesDir { get; }
    public string ConfigPath { get; }

    public ServerConfig Config { get; private set; }

    public ServerStorageService()
    {
        string? envRoot = Environment.GetEnvironmentVariable("GAMERX_SERVER_HOME");
        if (!string.IsNullOrWhiteSpace(envRoot))
        {
            RootDir = envRoot.Trim();
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            RootDir = Path.Combine(string.IsNullOrWhiteSpace(home) ? AppContext.BaseDirectory : home, ".gamerxserver");
        }

        DataDir = Path.Combine(RootDir, "data");
        GamesDir = Path.Combine(DataDir, "games");
        ConfigPath = Path.Combine(RootDir, "config.json");

        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(GamesDir);

        Config = LoadOrCreateConfig();
    }

    private ServerConfig LoadOrCreateConfig()
    {
        ServerConfig cfg = new();
        if (File.Exists(ConfigPath))
        {
            try
            {
                cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(ConfigPath), JsonOpts) ?? new ServerConfig();
            }
            catch { cfg = new ServerConfig(); }
        }

        // Allow env overrides for headless / SSH startup
        if (int.TryParse(Environment.GetEnvironmentVariable("GAMERX_PORT"), out int envPort) && envPort > 0)
            cfg.Port = envPort;
        string? envToken = Environment.GetEnvironmentVariable("GAMERX_API_TOKEN");
        if (!string.IsNullOrEmpty(envToken)) cfg.ApiToken = envToken;
        string? envModel = Environment.GetEnvironmentVariable("LUMINE_MODEL_URL");
        if (!string.IsNullOrWhiteSpace(envModel)) cfg.LumineModelUrl = envModel.TrimEnd('/');
        string? envRepo = Environment.GetEnvironmentVariable("GAMERX_MODEL_REPO");
        if (!string.IsNullOrWhiteSpace(envRepo)) cfg.ModelRepoUrl = NormalizeRepoUrl(envRepo);
        string? envModelFile = Environment.GetEnvironmentVariable("GAMERX_MODEL_FILE");
        if (!string.IsNullOrWhiteSpace(envModelFile)) cfg.DefaultModelFile = envModelFile.Trim();
        string? envProjFile = Environment.GetEnvironmentVariable("GAMERX_PROJECTOR_FILE");
        if (!string.IsNullOrWhiteSpace(envProjFile)) cfg.DefaultProjectorFile = envProjFile.Trim();
        string? envAuto = Environment.GetEnvironmentVariable("GAMERX_AUTO_BOOTSTRAP");
        if (string.Equals(envAuto, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(envAuto, "false", StringComparison.OrdinalIgnoreCase))
            cfg.AutoBootstrap = false;
        if (!string.IsNullOrWhiteSpace(cfg.ModelRepoUrl))
            cfg.ModelRepoUrl = NormalizeRepoUrl(cfg.ModelRepoUrl);
        if (string.IsNullOrWhiteSpace(cfg.ModelsDir))
            cfg.ModelsDir = Path.Combine(RootDir, "models");

        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, JsonOpts));
        }
        catch { /* non-fatal */ }

        return cfg;
    }

    private static string NormalizeRepoUrl(string raw)
    {
        string s = raw.Trim().TrimEnd('/');
        int idx = s.IndexOf("/tree/", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) s = s[..idx];
        return s;
    }

    public void UpdateModelConfig(string? repoUrl, string? modelFile, string? projectorFile)
    {
        if (!string.IsNullOrWhiteSpace(repoUrl))
            Config.ModelRepoUrl = NormalizeRepoUrl(repoUrl);
        if (!string.IsNullOrWhiteSpace(modelFile))
            Config.DefaultModelFile = Path.GetFileName(modelFile.Trim());
        if (!string.IsNullOrWhiteSpace(projectorFile))
            Config.DefaultProjectorFile = Path.GetFileName(projectorFile.Trim());

        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Config, JsonOpts));
        }
        catch { /* non-fatal */ }
    }

    public string GetGameDir(string gameId) => Path.Combine(GamesDir, SanitizeId(gameId));

    public List<RemoteGameRecord> ListGames()
    {
        var list = new List<RemoteGameRecord>();
        if (!Directory.Exists(GamesDir)) return list;

        foreach (string dir in Directory.GetDirectories(GamesDir))
        {
            string gameJson = Path.Combine(dir, "game.json");
            if (!File.Exists(gameJson)) continue;
            try
            {
                var rec = JsonSerializer.Deserialize<RemoteGameRecord>(File.ReadAllText(gameJson), JsonOpts);
                if (rec != null) list.Add(rec);
            }
            catch { /* skip corrupt entry */ }
        }
        return list.OrderByDescending(g => g.UpdatedAtUtc).ToList();
    }

    public RemoteGameRecord? GetGame(string gameId)
    {
        string gameJson = Path.Combine(GetGameDir(gameId), "game.json");
        if (!File.Exists(gameJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<RemoteGameRecord>(File.ReadAllText(gameJson), JsonOpts);
        }
        catch { return null; }
    }

    public RemoteGameRecord SaveGame(CreateGamePayload payload)
    {
        string id = string.IsNullOrWhiteSpace(payload.Id) ? Guid.NewGuid().ToString("N") : SanitizeId(payload.Id);
        string dir = GetGameDir(id);
        string installerDir = Path.Combine(dir, "installer");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(installerDir);

        var existing = GetGame(id);
        var rec = new RemoteGameRecord
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(payload.Name) ? "未命名游戏" : payload.Name.Trim(),
            ExecutablePath = payload.ExecutablePath?.Trim() ?? string.Empty,
            InstallerFileName = existing?.InstallerFileName ?? string.Empty,
            PlayerInstruction = payload.PlayerInstruction?.Trim() ?? string.Empty,
            UpdatedAtUtc = DateTime.UtcNow
        };

        if (payload.Keymap != null)
        {
            File.WriteAllText(Path.Combine(dir, "keymap.json"), JsonSerializer.Serialize(payload.Keymap, JsonOpts));
            if (payload.Keymap is JsonElement ke && ke.TryGetProperty("Name", out var kn))
                rec.KeymapGroupName = kn.GetString() ?? string.Empty;
        }

        if (payload.Task != null)
        {
            File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(payload.Task, JsonOpts));
            if (payload.Task is JsonElement te && te.TryGetProperty("Name", out var tn))
                rec.TaskName = tn.GetString() ?? string.Empty;
        }

        File.WriteAllText(Path.Combine(dir, "game.json"), JsonSerializer.Serialize(rec, JsonOpts));
        return rec;
    }

    public async Task<string> SaveInstallerStreamAsync(string gameId, string fileName, Stream body, CancellationToken ct)
    {
        string dir = GetGameDir(gameId);
        string installerDir = Path.Combine(dir, "installer");
        Directory.CreateDirectory(installerDir);

        string safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "installer.bin" : fileName);
        string destPath = Path.Combine(installerDir, safeName);

        await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true))
        {
            await body.CopyToAsync(fs, 262144, ct);
        }

        var rec = GetGame(gameId);
        if (rec != null)
        {
            rec.InstallerFileName = safeName;
            rec.UpdatedAtUtc = DateTime.UtcNow;
            File.WriteAllText(Path.Combine(dir, "game.json"), JsonSerializer.Serialize(rec, JsonOpts));
        }

        return destPath;
    }

    public bool DeleteGame(string gameId)
    {
        string dir = GetGameDir(gameId);
        if (!Directory.Exists(dir)) return false;
        Directory.Delete(dir, recursive: true);
        return true;
    }

    private static string SanitizeId(string id)
    {
        var chars = id.Trim().Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray();
        return chars.Length > 0 ? new string(chars) : Guid.NewGuid().ToString("N");
    }
}
