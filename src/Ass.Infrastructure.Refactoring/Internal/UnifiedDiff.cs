using System.Text;

namespace Ass.Infrastructure.Refactoring.Internal;

internal static class UnifiedDiff
{
    private const int Context = 3;
    private const long MaxCells = 16_000_000;

    /// <summary>Builds a unified diff of two texts (compared with line endings normalised to LF).</summary>
    public static (string Diff, int Added, int Removed) Create(string path, string oldText, string newText)
    {
        var a = Split(oldText);
        var b = Split(newText);
        var ops = Diff(a, b);

        var added = ops.Count(o => o.Kind == '+');
        var removed = ops.Count(o => o.Kind == '-');
        var sb = new StringBuilder();
        sb.Append("--- a/").Append(path).Append('\n');
        sb.Append("+++ b/").Append(path).Append('\n');

        var i = 0;
        while (i < ops.Count)
        {
            while (i < ops.Count && ops[i].Kind == ' ') i++;
            if (i >= ops.Count) break;
            var start = Math.Max(0, i - Context);
            var end = i;
            var lastChange = i;
            while (end < ops.Count && end - lastChange <= Context * 2)
            {
                if (ops[end].Kind != ' ') lastChange = end;
                end++;
            }
            end = Math.Min(ops.Count, lastChange + Context + 1);

            int oldStart = 1, newStart = 1;
            for (var k = 0; k < start; k++)
            {
                if (ops[k].Kind != '+') oldStart++;
                if (ops[k].Kind != '-') newStart++;
            }
            int oldCount = 0, newCount = 0;
            var body = new StringBuilder();
            for (var k = start; k < end; k++)
            {
                if (ops[k].Kind != '+') oldCount++;
                if (ops[k].Kind != '-') newCount++;
                body.Append(ops[k].Kind).Append(ops[k].Text).Append('\n');
            }
            sb.Append($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@\n").Append(body);
            i = end;
        }
        return (sb.ToString(), added, removed);
    }

    private readonly record struct Op(char Kind, string Text);

    private static string[] Split(string text)
    {
        var normalized = TextFormat.NormalizeLineEndings(text, "\n");
        if (normalized.Length == 0) return [];
        var lines = normalized.Split('\n');
        // Trailing newline yields an empty last element which is not a line.
        return normalized.EndsWith('\n') ? lines[..^1] : lines;
    }

    private static List<Op> Diff(string[] a, string[] b)
    {
        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;

        var ops = new List<Op>();
        for (var i = 0; i < prefix; i++) ops.Add(new Op(' ', a[i]));

        var am = a.Length - prefix - suffix;
        var bm = b.Length - prefix - suffix;
        if ((long)am * bm > MaxCells)
        {
            for (var i = 0; i < am; i++) ops.Add(new Op('-', a[prefix + i]));
            for (var j = 0; j < bm; j++) ops.Add(new Op('+', b[prefix + j]));
        }
        else
        {
            var lcs = new int[am + 1, bm + 1];
            for (var i = am - 1; i >= 0; i--)
                for (var j = bm - 1; j >= 0; j--)
                    lcs[i, j] = a[prefix + i] == b[prefix + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < am && y < bm)
            {
                if (a[prefix + x] == b[prefix + y]) { ops.Add(new Op(' ', a[prefix + x])); x++; y++; }
                else if (lcs[x + 1, y] >= lcs[x, y + 1]) ops.Add(new Op('-', a[prefix + x++]));
                else ops.Add(new Op('+', b[prefix + y++]));
            }
            while (x < am) ops.Add(new Op('-', a[prefix + x++]));
            while (y < bm) ops.Add(new Op('+', b[prefix + y++]));
        }

        for (var i = a.Length - suffix; i < a.Length; i++) ops.Add(new Op(' ', a[i]));
        return ops;
    }
}
