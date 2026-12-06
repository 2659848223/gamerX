using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace GamerX.App.Services;

public enum GameRunMode
{
    Local = 0,
    Hosted = 1,
    Split = 2
}

public sealed class GameProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "未命名游戏";
    public GameRunMode RunMode { get; set; } = GameRunMode.Local;
    public string ExecutablePath { get; set; } = string.Empty;
    public string? TaskId { get; set; }
    public string? KeymapGroupId { get; set; }
    public string? ServerId { get; set; }
    public string PlayerInstruction { get; set; } = string.Empty;

    public string ModeLabel => RunMode switch
    {
        GameRunMode.Hosted => "托管",
        GameRunMode.Split => "远程服务器",
        _ => "本地"
    };

    public override string ToString() => $"{Name}  ·  {ModeLabel}";
}

public sealed class GameCatalogService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _catalogPath;

    public GameCatalogService()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "gamerX");
        Directory.CreateDirectory(dir);
        _catalogPath = Path.Combine(dir, "games.json");
    }

    public List<GameProfile> Load()
    {
        if (!File.Exists(_catalogPath))
        {
            return new List<GameProfile>();
        }
        try
        {
            string json = File.ReadAllText(_catalogPath);
            return JsonSerializer.Deserialize<List<GameProfile>>(json) ?? new List<GameProfile>();
        }
        catch
        {
            return new List<GameProfile>();
        }
    }

    public void Save(IEnumerable<GameProfile> games)
    {
        string json = JsonSerializer.Serialize(games.ToList(), JsonOpts);
        File.WriteAllText(_catalogPath, json);
    }

    public static void LaunchGame(GameProfile game)
    {
        if (string.IsNullOrWhiteSpace(game.ExecutablePath) || !File.Exists(game.ExecutablePath))
        {
            throw new FileNotFoundException("找不到游戏可执行文件。", game.ExecutablePath);
        }
        var psi = new ProcessStartInfo
        {
            FileName = game.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(game.ExecutablePath) ?? string.Empty,
            UseShellExecute = true,
        };
        Process.Start(psi);
    }

    public static Dictionary<string, string> ParseKeyMapText(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split(new[] { '=', ':', '>' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                var from = parts[0].Trim();
                var to = parts[1].Trim();
                if (from.Length > 0 && to.Length > 0)
                {
                    map[from] = to;
                }
            }
        }
        return map;
    }

    public static string FormatKeyMapText(IReadOnlyDictionary<string, string> map) =>
        string.Join(Environment.NewLine, map.Select(kv => $"{kv.Key}={kv.Value}"));
}
