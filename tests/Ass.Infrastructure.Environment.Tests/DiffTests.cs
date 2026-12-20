namespace Ass.Infrastructure.Environment.Tests;

public class DiffTests
{
    /// <summary>Minimal patch applier used to verify the generated diff is correct.</summary>
    internal static string Apply(string oldText, string diff)
    {
        var src = UnifiedDiff.SplitLines(oldText);
        var result = new List<string>();
        var pos = 0;
        foreach (var raw in diff.Split('\n'))
        {
            if (raw.StartsWith("---") || raw.StartsWith("+++") || raw.Length == 0) continue;
            if (raw.StartsWith("@@"))
            {
                var m = System.Text.RegularExpressions.Regex.Match(raw, @"-(\d+)(?:,(\d+))?");
                var start = int.Parse(m.Groups[1].Value);
                var count = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1;
                var idx = count == 0 ? start : start - 1;
                while (pos < idx) result.Add(src[pos++]);
                continue;
            }
            var body = raw[1..];
            switch (raw[0])
            {
                case ' ': Assert.Equal(src[pos], body); result.Add(src[pos++]); break;
                case '-': Assert.Equal(src[pos], body); pos++; break;
                case '+': result.Add(body); break;
            }
        }
        while (pos < src.Count) result.Add(src[pos++]);
        return string.Join('\n', result);
    }

    private static string Lines(params string[] l) => string.Join('\n', l) + "\n";

    [Fact]
    public void Identical_text_produces_empty_diff()
    {
        var (d, a, r) = UnifiedDiff.Create("f", "a\nb\n", "a\nb\n");
        Assert.Equal("", d); Assert.Equal(0, a + r);
    }

    [Fact]
    public void New_file_diff_has_dev_null_header_and_counts()
    {
        var (d, a, r) = UnifiedDiff.Create("n.txt", null, "x\ny\n");
        Assert.StartsWith("--- /dev/null\n+++ b/n.txt\n@@ -0,0 +1,2 @@\n+x\n+y\n", d);
        Assert.Equal(2, a); Assert.Equal(0, r);
    }

    [Fact]
    public void Single_line_change_has_context_and_counts()
    {
        var old = Lines("1", "2", "3", "4", "5", "6", "7", "8", "9");
        var @new = Lines("1", "2", "3", "4", "FIVE", "6", "7", "8", "9");
        var (d, a, r) = UnifiedDiff.Create("f", old, @new);
        Assert.Contains("@@ -2,7 +2,7 @@", d);
        Assert.Contains("-5\n+FIVE\n", d);
        Assert.Equal((1, 1), (a, r));
    }

    [Fact]
    public void Distant_changes_form_separate_hunks()
    {
        var old = Lines(Enumerable.Range(1, 30).Select(i => i.ToString()).ToArray());
        var @new = old.Replace("\n3\n", "\nthree\n").Replace("\n28\n", "\ntwenty-eight\n");
        var (d, _, _) = UnifiedDiff.Create("f", old, @new);
        Assert.Equal(2, d.Split('\n').Count(l => l.StartsWith("@@")));
    }

    [Theory]
    [InlineData("a\nb\nc\n", "a\nX\nc\n")]
    [InlineData("a\nb\nc\n", "a\nb\nc\nd\ne\n")]
    [InlineData("a\nb\nc\n", "")]
    [InlineData("", "a\nb\n")]
    [InlineData("a\nb\nc\nd\ne\nf\ng\nh\ni\nj\nk\nl\nm\nn\n", "b\nc\nd\ne\nf\nG\nh\ni\nj\nk\nl\nm\nn\no\n")]
    public void Applying_diff_to_old_yields_new(string old, string @new)
    {
        var (d, _, _) = UnifiedDiff.Create("f", old.Length == 0 ? "" : old, @new);
        var applied = Apply(old, d);
        Assert.Equal(string.Join('\n', UnifiedDiff.SplitLines(@new)), applied);
    }

    /// <summary>
    /// The changes the generator must keep producing line for line, whatever its internals: common head and tail are kept, the middle is a
    /// textbook LCS table over the line texts, walked with deletions preferred on ties.
    /// </summary>
    private static List<(char Op, string Text)> ReferenceChanges(List<string> a, List<string> b)
    {
        var prefix = 0;
        while (prefix < a.Count && prefix < b.Count && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[a.Count - 1 - suffix] == b[b.Count - 1 - suffix]) suffix++;
        a = a.GetRange(prefix, a.Count - prefix - suffix);
        b = b.GetRange(prefix, b.Count - prefix - suffix);

        var lcs = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var ops = new List<(char, string)>();
        int x = 0, y = 0;
        while (x < a.Count || y < b.Count)
        {
            if (x < a.Count && y < b.Count && a[x] == b[y]) { x++; y++; }
            else if (x < a.Count && (y >= b.Count || lcs[x + 1, y] >= lcs[x, y + 1])) { ops.Add(('-', a[x])); x++; }
            else { ops.Add(('+', b[y])); y++; }
        }
        return ops;
    }

    [Fact]
    public void Random_edits_give_the_reference_lcs_changes_and_a_patch_that_applies()
    {
        var rnd = new Random(1234);
        string[] vocabulary = ["a", "b", "c", "dd", "ee", "", "  x", "y  ", "same", "Same"];
        for (var round = 0; round < 400; round++)
        {
            var a = Enumerable.Range(0, rnd.Next(0, 30)).Select(_ => vocabulary[rnd.Next(vocabulary.Length)]).ToList();
            var b = rnd.Next(3) == 0
                ? Enumerable.Range(0, rnd.Next(0, 30)).Select(_ => vocabulary[rnd.Next(vocabulary.Length)]).ToList()
                : a.Where(_ => rnd.Next(5) != 0).SelectMany(l => rnd.Next(6) == 0 ? new[] { l, vocabulary[rnd.Next(vocabulary.Length)] } : [l]).ToList();
            var oldText = a.Count == 0 ? "" : string.Join('\n', a) + "\n";
            var newText = b.Count == 0 ? "" : string.Join('\n', b) + "\n";

            var (diff, added, removed) = UnifiedDiff.Create("f.txt", oldText, newText);
            var reference = ReferenceChanges(a, b);
            Assert.Equal(reference.Count(o => o.Op == '+'), added);
            Assert.Equal(reference.Count(o => o.Op == '-'), removed);
            if (added == 0 && removed == 0) { Assert.Equal("", diff); continue; }

            // Changed lines appear in the diff exactly as, and in the order, the reference produces them.
            var changes = diff.Split('\n').Skip(2).Where(l => l.Length > 0 && l[0] is '+' or '-').Select(l => (l[0], l[1..])).ToList();
            Assert.Equal(reference, changes);
            Assert.Equal(string.Join('\n', b), Apply(oldText, diff));
        }
    }
}
