using System.Text;

namespace Ass.Cli.Adapters;

internal static class ToolArguments
{
    /// <summary>One-line "key=value, ..." summary; long values are shortened (the renderer truncates the total).</summary>
    public static string Summarize(IReadOnlyDictionary<string, object?>? args, int maxValue = 60)
    {
        if (args is null || args.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var (k, v) in args)
        {
            if (sb.Length > 0) sb.Append(", ");
            var text = (v?.ToString() ?? "null").ReplaceLineEndings(" ");
            if (text.Length > maxValue) text = text[..(maxValue - 1)] + "…";
            sb.Append(k).Append('=').Append(text);
        }
        return sb.ToString();
    }

    public static string? GetString(IReadOnlyDictionary<string, object?>? args, string key)
    {
        if (args is null) return null;
        foreach (var (k, v) in args)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v?.ToString();
        return null;
    }
}
