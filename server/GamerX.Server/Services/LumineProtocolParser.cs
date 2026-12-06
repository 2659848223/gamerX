using System.Text.RegularExpressions;
using GamerX.Server.Models;

namespace GamerX.Server.Services;

/// <summary>
/// Official Lumine 2 action parser (strips Qwen &lt;think&gt;...&lt;/think&gt;, extracts optional thought,
/// splits dx/dy/wheel evenly across 6 slices).
/// </summary>
public static class LumineProtocolParser
{
    private const string ActionStart = "<|action_start|>";
    private const string ActionSep = "<|action_sep|>";
    private const string ActionEnd = "<|action_end|>";
    private const string ThoughtStart = "<|thought_start|>";
    private const string ThoughtEnd = "<|thought_end|>";
    private const int SliceCount = 6;
    private const int MaxMouseDelta = 10000;
    private const int MaxWheelDelta = 120;

    private static readonly Regex ThinkBlockRegex = new(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.Compiled);

    public static (bool Ok, string? Thought, List<ActionSliceDto> Slices, string? Error) Parse(string raw)
    {
        string cleaned = StripQwenThinking(raw).Trim();
        int actionPos = cleaned.IndexOf(ActionStart, StringComparison.Ordinal);
        if (actionPos < 0 || !cleaned.EndsWith(ActionEnd, StringComparison.Ordinal))
            return (false, null, new(), "Expected one complete Lumine 2 action block");

        string? thought = null;
        string prefix = cleaned[..actionPos].Trim();
        if (prefix.Length > 0)
        {
            if (!prefix.StartsWith(ThoughtStart, StringComparison.Ordinal) ||
                !prefix.EndsWith(ThoughtEnd, StringComparison.Ordinal))
                return (false, null, new(), "Expected an optional delimited thought before the action");

            thought = prefix[ThoughtStart.Length..^ThoughtEnd.Length].Trim();
            if (string.IsNullOrEmpty(thought)) thought = null;
        }

        string body = cleaned[(actionPos + ActionStart.Length)..^ActionEnd.Length];
        string[] fields = body.Split(ActionSep, StringSplitOptions.None);
        if (fields.Length < 2 || fields.Length > 1 + SliceCount)
            return (false, null, new(), "Expected between 1 and 6 key fields");

        string[] mouseTokens = fields[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (mouseTokens.Length != 3 ||
            !int.TryParse(mouseTokens[0], out int dx) ||
            !int.TryParse(mouseTokens[1], out int dy) ||
            !int.TryParse(mouseTokens[2], out int wheel))
            return (false, null, new(), "Mouse field must contain three integers: dx dy wheel");

        if (Math.Abs(dx) > MaxMouseDelta || Math.Abs(dy) > MaxMouseDelta || Math.Abs(wheel) > MaxWheelDelta)
            return (false, null, new(), "Mouse input exceeds Lumine 2 limits");

        int[] dxs = SplitEvenly(dx, SliceCount);
        int[] dys = SplitEvenly(dy, SliceCount);
        int supplied = fields.Length - 1;
        int[] wheels = SplitEvenly(wheel, supplied);

        var slices = new List<ActionSliceDto>(SliceCount);
        for (int i = 0; i < SliceCount; i++)
        {
            var keys = i < supplied
                ? fields[i + 1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList()
                : new List<string>();

            slices.Add(new ActionSliceDto
            {
                Dx = dxs[i],
                Dy = dys[i],
                Wheel = i < supplied ? wheels[i] : 0,
                Keys = keys
            });
        }

        return (true, thought, slices, null);
    }

    private static string StripQwenThinking(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = ThinkBlockRegex.Replace(text, string.Empty);
        int unclosed = s.LastIndexOf("<think>", StringComparison.Ordinal);
        if (unclosed >= 0) s = s[..unclosed];
        return s.Replace("</think>", string.Empty, StringComparison.Ordinal);
    }

    private static int[] SplitEvenly(int total, int count)
    {
        var arr = new int[count];
        if (count <= 0) return arr;
        int sign = total < 0 ? -1 : 1;
        int abs = Math.Abs(total);
        int q = abs / count;
        int r = abs % count;
        for (int i = 0; i < count; i++)
            arr[i] = sign * (q + (i < r ? 1 : 0));
        return arr;
    }
}
