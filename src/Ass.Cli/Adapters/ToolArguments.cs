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
            sb.Append(k).Append('=').Append(Shorten(v?.ToString() ?? "null", maxValue));
        }
        return sb.ToString();
    }

    /// <summary>
    /// The value on one line, cut to <paramref name="max"/> characters. Only the start of a long value is normalised: a line ending
    /// shrinks to one space from at most two characters, so twice the limit is always enough to fill it.
    /// </summary>
    internal static string Shorten(string value, int max)
    {
        var head = value.Length > 2 * max + 2 ? value[..(2 * max + 2)] : value;
        var text = head.ReplaceLineEndings(" ");
        return text.Length > max ? text[..(max - 1)] + "…" : text;
    }

    public static string? GetString(IReadOnlyDictionary<string, object?>? args, string key)
    {
        if (args is null) return null;
        foreach (var (k, v) in args)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v?.ToString();
        return null;
    }
}
