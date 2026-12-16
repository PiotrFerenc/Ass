using System.Text;

namespace Ass.Infrastructure.Environment;

/// <summary>Small unified-diff generator (LCS on the changed middle part, 3 lines of context).</summary>
internal static class UnifiedDiff
{
    private const int Context = 3;
    private const long MaxLcsCells = 4_000_000;

    private enum Op { Keep, Del, Add }

    public static (string Diff, int Added, int Removed) Create(string path, string? oldText, string newText)
    {
        var isNew = oldText is null;
        var a = SplitLines(oldText ?? string.Empty);
        var b = SplitLines(newText);
        var ops = ComputeOps(a, b);

        var added = ops.Count(o => o.Op == Op.Add);
        var removed = ops.Count(o => o.Op == Op.Del);
        if (added == 0 && removed == 0) return (string.Empty, 0, 0);

        var sb = new StringBuilder();
        sb.Append(isNew ? "--- /dev/null\n" : $"--- a/{path}\n");
        sb.Append($"+++ b/{path}\n");

        // Group changes into hunks.
        var i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Op == Op.Keep) { i++; continue; }
            var start = Math.Max(0, i - Context);
            var end = i;
            var lastChange = i;
            var j = i;
            while (j < ops.Count)
            {
                if (ops[j].Op != Op.Keep) { lastChange = j; end = Math.Min(ops.Count, j + Context + 1); }
                else if (j > lastChange + 2 * Context) break;
                j++;
            }
            end = Math.Min(ops.Count, lastChange + Context + 1);

            int oldStart = 0, newStart = 0, oldCount = 0, newCount = 0;
            var firstOld = true; var firstNew = true;
            for (var k = start; k < end; k++)
            {
                if (ops[k].Op != Op.Add) { if (firstOld) { oldStart = ops[k].OldIndex + 1; firstOld = false; } oldCount++; }
                if (ops[k].Op != Op.Del) { if (firstNew) { newStart = ops[k].NewIndex + 1; firstNew = false; } newCount++; }
            }
            if (firstOld) oldStart = ops[start].OldIndex; // empty side: unified diff convention (line before)
            if (firstNew) newStart = ops[start].NewIndex;
            sb.Append($"@@ -{Range(oldStart, oldCount)} +{Range(newStart, newCount)} @@\n");
            for (var k = start; k < end; k++)
            {
                sb.Append(ops[k].Op switch { Op.Keep => ' ', Op.Del => '-', _ => '+' }).Append(ops[k].Text).Append('\n');
            }
            i = end;
        }
        return (sb.ToString(), added, removed);
    }

    private static string Range(int start, int count) => count == 1 ? start.ToString() : $"{start},{count}";

    internal static List<string> SplitLines(string text)
    {
        if (text.Length == 0) return [];
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private readonly record struct Entry(Op Op, string Text, int OldIndex, int NewIndex);

    private static List<Entry> ComputeOps(List<string> a, List<string> b)
    {
        var prefix = 0;
        while (prefix < a.Count && prefix < b.Count && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[a.Count - 1 - suffix] == b[b.Count - 1 - suffix]) suffix++;

        var result = new List<Entry>(a.Count + b.Count);
        for (var i = 0; i < prefix; i++) result.Add(new Entry(Op.Keep, a[i], i, i));

        var n = a.Count - prefix - suffix;
        var m = b.Count - prefix - suffix;
        if ((long)(n + 1) * (m + 1) > MaxLcsCells)
        {
            for (var i = 0; i < n; i++) result.Add(new Entry(Op.Del, a[prefix + i], prefix + i, prefix));
            for (var j = 0; j < m; j++) result.Add(new Entry(Op.Add, b[prefix + j], prefix + n, prefix + j));
        }
        else
        {
            var lcs = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[prefix + i] == b[prefix + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[prefix + x] == b[prefix + y]) { result.Add(new Entry(Op.Keep, a[prefix + x], prefix + x, prefix + y)); x++; y++; }
                else if (x < n && (y >= m || lcs[x + 1, y] >= lcs[x, y + 1])) { result.Add(new Entry(Op.Del, a[prefix + x], prefix + x, prefix + y)); x++; }
                else { result.Add(new Entry(Op.Add, b[prefix + y], prefix + x, prefix + y)); y++; }
            }
        }

        for (var s = 0; s < suffix; s++)
        {
            var oi = a.Count - suffix + s; var ni = b.Count - suffix + s;
            result.Add(new Entry(Op.Keep, a[oi], oi, ni));
        }
        return result;
    }
}
