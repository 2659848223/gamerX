using System.IO;
using System.Text;
using System.Text.Json;

namespace GamerX.App.Services;

public sealed class KeyBindingEntry
{
    public string Key { get; set; } = "W";
    public string Action { get; set; } = "向前移动";
    public string RemapTo { get; set; } = string.Empty; // optional physical remap
}

public sealed class KeymapGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "通用键位组";
    public List<KeyBindingEntry> Bindings { get; set; } = new();

    public override string ToString() => $"{Name} ({Bindings.Count} 键)";

    public Dictionary<string, string> ToPhysicalOverrides()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in Bindings)
        {
            if (!string.IsNullOrWhiteSpace(b.Key) &&
                !string.IsNullOrWhiteSpace(b.RemapTo) &&
                !string.Equals(b.Key.Trim(), b.RemapTo.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                map[b.Key.Trim()] = b.RemapTo.Trim();
            }
        }
        return map;
    }

    public string FormatForLuminePrompt()
    {
        if (Bindings.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("**当前游戏的基础按键介绍**");
        foreach (var b in Bindings)
        {
            if (string.IsNullOrWhiteSpace(b.Key)) continue;
            string desc = string.IsNullOrWhiteSpace(b.Action) ? b.Key.Trim() : b.Action.Trim();
            sb.AppendLine($"{desc}: {b.Key.Trim()}");
        }
        return sb.ToString();
    }
}

public sealed class PromptBlock
{
    public string Kind { get; set; } = "任务说明";
    public string Content { get; set; } = string.Empty;
}

public sealed class ActivityTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新任务";
    public bool ReasoningMode { get; set; } = true; // Lumine 2: Adaptive Thinking vs Instant
    public List<PromptBlock> Blocks { get; set; } = new();

    // Primary task instruction text (also backward-compatible with legacy Blocks)
    public string Guide { get; set; } = string.Empty;

    public override string ToString() => Name;

    public string GetCombinedGuideText()
    {
        if (!string.IsNullOrWhiteSpace(Guide))
            return Guide.Trim();

        if (Blocks.Count > 0)
        {
            var parts = Blocks
                .Where(b => !string.IsNullOrWhiteSpace(b.Content))
                .Select(b => b.Content.Trim())
                .ToList();
            if (parts.Count > 0)
                return string.Join(Environment.NewLine + Environment.NewLine, parts);
        }

        return string.Empty;
    }

    public string SummaryText()
    {
        string text = GetCombinedGuideText();
        return string.IsNullOrWhiteSpace(text) ? "暂无任务提示词" : text.Replace("\r\n", " ").Replace("\n", " ");
    }

    /// <summary>
    /// Assemble official LumineResearch/Lumine2 Chinese system prompt
    /// matching client/prompts/games/*_cn.txt + client/prompts/modes/(reasoning|instant).txt.
    /// </summary>
    public string BuildLumineSystemPrompt(string gameName, KeymapGroup? keymap, string playerInstruction)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是一名经验丰富的 PC 玩家，熟练使用键盘和鼠标进行高水平操作。你熟知游戏机制和操作节奏，能够根据当前目标从实时画面中迅速提取关键信息，并做出精准决策。");
        sb.AppendLine();
        sb.AppendLine("你会接收按 200ms 间隔采样的连续历史画面及其对应的已执行动作。请结合历史画面、历史动作、当前画面和当前目标，规划接下来 200ms 内的操作。操作由 6 个时间片组成，每个时间片间隔 33ms；每步动作从对应时刻开始持续 33ms，直到下一步开始。");
        sb.AppendLine();
        sb.AppendLine("你有两种运行模式：");
        sb.AppendLine();
        sb.AppendLine("1. Instant 模式");
        sb.AppendLine("- 始终只输出动作。");
        sb.AppendLine("- 禁止输出任何思考内容。");
        sb.AppendLine();
        sb.AppendLine("2. Adaptive Thinking 模式");
        sb.AppendLine("- 默认只输出动作。");
        sb.AppendLine("- 只有在当前局势发生明显变化、先前策略不再适用、需要重新判断目标或调整战术时，才允许输出思考内容。");
        sb.AppendLine("- 若当前情境延续前一策略、目标未变化、画面无明显新信息，则不要输出思考内容，直接输出动作。");
        sb.AppendLine("- 即使输出思考内容，也必须同时输出动作。");
        sb.AppendLine();
        sb.AppendLine("**输出格式**");
        sb.AppendLine("- Instant 模式，或 Adaptive Thinking 模式下无需思考时：");
        sb.AppendLine("<|action_start|>dx dy wheel<|action_sep|> k1 k2 k3<|action_sep|> k4 k5<|action_sep|> k6<|action_sep|> k7<|action_sep|> k8<|action_sep|> k9 k10<|action_end|>");
        sb.AppendLine();
        sb.AppendLine("- Adaptive Thinking 模式下确有必要思考时：");
        sb.AppendLine("<|thought_start|>思考内容<|thought_end|><|action_start|>dx dy wheel<|action_sep|> k1 k2 k3<|action_sep|> k4 k5<|action_sep|> k6<|action_sep|> k7<|action_sep|> k8<|action_sep|> k9 k10<|action_end|>");
        sb.AppendLine();
        sb.AppendLine("**说明**");
        sb.AppendLine("1. 键鼠动作必须始终输出，并且放在<|action_start|>和<|action_end|>标签内。");
        sb.AppendLine("2. Adaptive Thinking 模式下，仅当确有必要时，才允许输出思考内容，并且必须放在 <|thought_start|>和<|thought_end|> 标签内。");
        sb.AppendLine("3. 鼠标位移：首先给出相对位移 dx, dy 以及滚轮量 wheel。");
        sb.AppendLine("- dx>0 表示鼠标向右移动，dx<0 表示鼠标向左移动。");
        sb.AppendLine("- dy>0 表示鼠标向下移动，dy<0 表示鼠标向上移动。");
        sb.AppendLine("- wheel>0 表示滚轮上滚，wheel<0 表示滚轮下滚。");
        sb.AppendLine("4. 按键序列：鼠标位移之后，必须列出 6 组按键，每组对应 33ms。");
        sb.AppendLine("- 同组内多个按键用空格分隔。");
        sb.AppendLine("- 不同组之间用<|action_sep|>分隔。");
        sb.AppendLine("- 若某组无按键，则该组留空，但必须保留<|action_sep|>。");
        sb.AppendLine("5. 每个按键名称必须严格使用下方“合法按键名称”中的写法。");
        sb.AppendLine("6. 只输出符合格式的纯字符串，不换行、不加解释、不加引号。");
        sb.AppendLine();
        sb.AppendLine("**合法按键名称**");
        sb.AppendLine("- 鼠标按键: LB RB MB");
        sb.AppendLine("- 数字键: Zero One Two Three Four Five Six Seven Eight Nine");
        sb.AppendLine("- 字母键: A B C D E F G H I J K L M N O P Q R S T U V W X Y Z");
        sb.AppendLine("- 功能键: F1 F2 F3 F4 F5 F6 F7 F8 F9 F10 F11 F12");
        sb.AppendLine("- 控制键: Caps Esc Alt Ctrl Shift RAlt RCtrl RShift Space Tab Backspace Enter");
        sb.AppendLine("- 截屏键: PrintScreen");
        sb.AppendLine("- 编辑键: Insert Delete");
        sb.AppendLine("- 导航键: Home End PageUp PageDown Left Up Right Down");
        sb.AppendLine("- 符号键: ; = , - . / ` [ \\ ] '");
        sb.AppendLine();
        sb.AppendLine("**按键约束**");
        sb.AppendLine("- Alt Ctrl Shift 默认表示左 Alt 左 Ctrl 左 Shift；RAlt RCtrl RShift 分别表示右 Alt 右 Ctrl 右 Shift。");
        sb.AppendLine("- 数字键必须用英文名：1 输出为 One，2 输出为 Two，禁止直接输出 1/2/3/4。");
        sb.AppendLine("- 鼠标键必须用 LB/RB/MB，分别代表鼠标左键、右键和中键，禁止输出 LMB/RMB/MMB。");
        sb.AppendLine("- 禁止输出不在合法按键名称列表中的任何按键。");
        sb.AppendLine();
        sb.AppendLine("**当前进行的游戏**");
        sb.AppendLine(gameName);
        sb.AppendLine();

        if (keymap != null && keymap.Bindings.Count > 0)
        {
            sb.AppendLine(keymap.FormatForLuminePrompt());
        }

        string guideText = GetCombinedGuideText();
        string playerText = playerInstruction?.Trim() ?? string.Empty;
        string objective;
        if (!string.IsNullOrWhiteSpace(guideText) && !string.IsNullOrWhiteSpace(playerText))
            objective = $"{guideText}\n\n{playerText}";
        else if (!string.IsNullOrWhiteSpace(guideText))
            objective = guideText;
        else if (!string.IsNullOrWhiteSpace(playerText))
            objective = playerText;
        else
            objective = $"完成任务：{Name}";

        if (ReasoningMode)
        {
            sb.AppendLine("**运行模式**");
            sb.AppendLine("Adaptive Thinking");
            sb.AppendLine();
            sb.AppendLine("**总体目标**");
            sb.AppendLine(objective);
            sb.AppendLine();
            sb.AppendLine("**历史思考**");
            sb.AppendLine("下面依次提供最多 15 轮曾触发思考的历史记录，按时间从早到晚排列。每轮包含当时的图片、动作和思考过程。未触发思考、仅输出动作的中间帧不会保留，因此各轮之间可能相隔多帧，并非连续历史；其中的信息也可能已经过时，仅供参考。");
            sb.AppendLine("最后一轮思考代表当前计划，默认延续执行。其后为连续执行帧，相邻帧间隔 200 ms。结合最新画面判断当前计划的执行状态：若仍适用且未完成，则继续执行；若已完成，或最新观察表明计划不再适用，则重新规划。");
        }
        else
        {
            sb.AppendLine("**运行模式**");
            sb.AppendLine("Instant");
            sb.AppendLine();
            sb.AppendLine("**当前目标**");
            sb.AppendLine(objective);
        }

        return sb.ToString();
    }
}

public sealed class TaskLibraryService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _tasksPath;

    public TaskLibraryService()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "gamerX");
        Directory.CreateDirectory(dir);
        _tasksPath = Path.Combine(dir, "tasks.json");
    }

    public List<ActivityTask> Load()
    {
        if (!File.Exists(_tasksPath))
        {
            return new List<ActivityTask>
            {
                new()
                {
                    Name = "日常探索示例",
                    ReasoningMode = true,
                    Guide = "沿主路径向前探索，遇到可交互宝箱或任务目标时靠近并交互。血量偏低或遇到危险区域时优先闪避。"
                }
            };
        }
        try
        {
            var list = JsonSerializer.Deserialize<List<ActivityTask>>(File.ReadAllText(_tasksPath))
                       ?? new List<ActivityTask>();
            foreach (var t in list)
            {
                if (string.IsNullOrWhiteSpace(t.Guide) && t.Blocks.Count > 0)
                    t.Guide = t.GetCombinedGuideText();
            }
            return list;
        }
        catch
        {
            return new List<ActivityTask>();
        }
    }

    public void Save(IEnumerable<ActivityTask> tasks)
    {
        File.WriteAllText(_tasksPath, JsonSerializer.Serialize(tasks.ToList(), JsonOpts));
    }

    public static void ExportShareFile(ActivityTask task, string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(task, JsonOpts));
    }

    public static ActivityTask ImportShareFile(string path)
    {
        var loaded = JsonSerializer.Deserialize<ActivityTask>(File.ReadAllText(path))
                     ?? throw new InvalidDataException("任务分享文件格式无效。");
        loaded.Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(loaded.Name))
            loaded.Name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(loaded.Guide) && loaded.Blocks.Count > 0)
            loaded.Guide = loaded.GetCombinedGuideText();
        return loaded;
    }
}
