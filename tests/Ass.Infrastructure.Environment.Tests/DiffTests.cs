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
}
