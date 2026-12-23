using System.Text;

namespace Ass.Application.Common;

public static class UnifiedDiff
{
    private const int Context = 3;
    private const long MaxCells = 16_000_000;
    /// <summary>Above this many changed lines the O(D²) trace of the fast path is not worth keeping.</summary>
    private const int MaxEditDistance = 2_000;

    /// <summary>
    /// Builds a unified diff of two texts, compared with CRLF read as LF; empty when no line differs. A null <paramref name="oldText"/>
    /// is a file that does not exist yet.
    /// </summary>
    public static (string Diff, int Added, int Removed) Create(string path, string? oldText, string newText)
    {
        var ops = Diff(Split(oldText ?? ""), Split(newText));
        var added = ops.Count(o => o.Kind == '+');
        var removed = ops.Count(o => o.Kind == '-');
        if (added + removed == 0) return ("", 0, 0);

        var sb = new StringBuilder(oldText is null ? "--- /dev/null\n" : $"--- a/{path}\n").Append($"+++ b/{path}\n");
        int next = 0, oldLine = 0, newLine = 0;   // the first operation not handled yet, and the lines of both texts before it
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind == ' ') continue;
            for (var start = Math.Max(0, i - Context); next < start; next++) { oldLine++; newLine++; }   // only unchanged lines lie between hunks
            // Changes whose contexts touch share a hunk.
            var last = i;
            for (var k = i + 1; k < ops.Count && k - last <= 2 * Context + 1; k++)
                if (ops[k].Kind != ' ') last = k;

            int oldBefore = oldLine, newBefore = newLine;
            var body = new StringBuilder();
            for (var end = Math.Min(ops.Count, last + Context + 1); next < end; next++)
            {
                if (ops[next].Kind != '+') oldLine++;
                if (ops[next].Kind != '-') newLine++;
                body.Append(ops[next].Kind).Append(ops[next].Text).Append('\n');
            }
            sb.Append($"@@ -{Range(oldBefore, oldLine)} +{Range(newBefore, newLine)} @@\n").Append(body);
            i = next - 1;
        }
        return (sb.ToString(), added, removed);
    }

    /// <summary>"start,count", "start" for one line; an empty side names the line before it.</summary>
    private static string Range(int before, int after) => (after - before) switch { 0 => $"{before},0", 1 => $"{after}", var count => $"{before + 1},{count}" };

    private readonly record struct Op(char Kind, string Text);

    private static string[] Split(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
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

        var ops = new List<Op>(Math.Max(a.Length, b.Length) + 16);
        for (var i = 0; i < prefix; i++) ops.Add(new Op(' ', a[i]));

        var am = a.Length - prefix - suffix;
        var bm = b.Length - prefix - suffix;
        if (am == 0 || bm == 0)
        {
            for (var i = 0; i < am; i++) ops.Add(new Op('-', a[prefix + i]));
            for (var j = 0; j < bm; j++) ops.Add(new Op('+', b[prefix + j]));
        }
        else
        {
            // Lines become small integers once, so the comparisons below are integer comparisons.
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            int Id(string line)
            {
                if (!ids.TryGetValue(line, out var id)) { id = ids.Count; ids[line] = id; }
                return id;
            }
            var x = new int[am];
            var y = new int[bm];
            for (var i = 0; i < am; i++) x[i] = Id(a[prefix + i]);
            for (var j = 0; j < bm; j++) y[j] = Id(b[prefix + j]);

            // Edits change few lines of possibly long files: Myers' algorithm costs O((N+M)·D) time and O(D²)
            // memory for D changed lines, where the LCS table costs N·M regardless. Only when the texts differ too
            // much for that does the table (small inputs) or a plain replace (large ones) take over.
            var script = Myers(x, y, MaxEditDistance);
            if (script is null && (long)am * bm <= MaxCells) script = Lcs(x, y);
            if (script is null)
            {
                for (var i = 0; i < am; i++) ops.Add(new Op('-', a[prefix + i]));
                for (var j = 0; j < bm; j++) ops.Add(new Op('+', b[prefix + j]));
            }
            else
            {
                int i = 0, j = 0;
                foreach (var kind in script)
                {
                    if (kind == ' ') { ops.Add(new Op(' ', a[prefix + i])); i++; j++; }
                    else if (kind == '-') ops.Add(new Op('-', a[prefix + i++]));
                    else ops.Add(new Op('+', b[prefix + j++]));
                }
            }
        }

        for (var i = a.Length - suffix; i < a.Length; i++) ops.Add(new Op(' ', a[i]));
        return ops;
    }

    /// <summary>Shortest edit script (' ', '-', '+'), or null when it needs more than <paramref name="maxDistance"/> edits.</summary>
    private static List<char>? Myers(int[] a, int[] b, int maxDistance)
    {
        int n = a.Length, m = b.Length;
        var limit = Math.Min(n + m, maxDistance);
        var offset = limit + 1;
        var v = new int[2 * limit + 3];
        var trace = new List<int[]>();
        for (var d = 0; d <= limit; d++)
        {
            // state before round d: diagonals -d-1..d+1 are all that round d (and the walk back) read
            var saved = new int[2 * d + 3];
            Array.Copy(v, offset - d - 1, saved, 0, saved.Length);
            trace.Add(saved);
            for (var k = -d; k <= d; k += 2)
            {
                // prefer a deletion when both reach equally far, so removed lines come before added ones
                var down = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]);
                var x = down ? v[offset + k + 1] : v[offset + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                v[offset + k] = x;
                if (x >= n && y >= m) return Backtrack(trace, d, n, m);
            }
        }
        return null;
    }

    private static List<char> Backtrack(List<int[]> trace, int distance, int n, int m)
    {
        var script = new List<char>(n + m);
        int x = n, y = m;
        for (var d = distance; d > 0; d--)
        {
            var saved = trace[d];
            int At(int k) => saved[k + d + 1];
            var k = x - y;
            var down = k == -d || (k != d && At(k - 1) < At(k + 1));
            var prevK = down ? k + 1 : k - 1;
            var prevX = At(prevK);
            var prevY = prevX - prevK;
            while (x > prevX && y > prevY) { script.Add(' '); x--; y--; }
            script.Add(down ? '+' : '-');
            x = prevX;
            y = prevY;
        }
        while (x > 0 && y > 0) { script.Add(' '); x--; y--; }
        script.Reverse();
        return script;
    }

    private static List<char> Lcs(int[] a, int[] b)
    {
        int am = a.Length, bm = b.Length;
        var lcs = new int[am + 1, bm + 1];
        for (var i = am - 1; i >= 0; i--)
            for (var j = bm - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var script = new List<char>(am + bm);
        int x = 0, y = 0;
        while (x < am && y < bm)
        {
            if (a[x] == b[y]) { script.Add(' '); x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) { script.Add('-'); x++; }
            else { script.Add('+'); y++; }
        }
        while (x++ < am) script.Add('-');
        while (y++ < bm) script.Add('+');
        return script;
    }
}
