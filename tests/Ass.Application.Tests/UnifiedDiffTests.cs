using System.Diagnostics;
using Ass.Application.Common;

namespace Ass.Application.Tests;

public class UnifiedDiffTests
{
    /// <summary>Applies a unified diff to the old text; a correct diff reproduces the new text.</summary>
    private static string Apply(string oldText, string diff)
    {
        var old = oldText.Split('\n').ToList();
        if (old.Count > 0 && old[^1].Length == 0) old.RemoveAt(old.Count - 1);
        var result = new List<string>();
        var pos = 0;
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("+++", StringComparison.Ordinal) || line.Length == 0) continue;
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var range = line.Split(' ')[1].TrimStart('-').Split(',');
                var target = int.Parse(range[0]) - (range is [_, "0"] ? 0 : 1); // an empty old range names the line before it
                while (pos < target) result.Add(old[pos++]);
                continue;
            }
            switch (line[0])
            {
                case ' ': Assert.Equal(old[pos], line[1..]); result.Add(old[pos++]); break;
                case '-': Assert.Equal(old[pos], line[1..]); pos++; break;
                case '+': result.Add(line[1..]); break;
            }
        }
        while (pos < old.Count) result.Add(old[pos++]);
        return string.Join('\n', result) + (result.Count > 0 ? "\n" : "");
    }

    [Fact]
    public void RemovedLinesComeBeforeAddedOnes_WithContext()
    {
        var (diff, added, removed) = UnifiedDiff.Create("A.cs", "a\nb\nc\nd\ne\n", "a\nb\nX\nd\ne\n");
        Assert.Equal((1, 1), (added, removed));
        Assert.Equal("--- a/A.cs\n+++ b/A.cs\n@@ -1,5 +1,5 @@\n a\n b\n-c\n+X\n d\n e\n", diff);
    }

    [Fact]
    public void RandomEdits_ProduceADiffThatReproducesTheNewText_AndIsMinimal()
    {
        var rng = new Random(1234);
        string[] vocabulary = ["a", "b", "cc", "", "  x", "y  ", "same", "Same"];
        for (var round = 0; round < 300; round++)
        {
            var a = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => vocabulary[rng.Next(vocabulary.Length)]).ToList();
            var b = new List<string>(a);
            for (var e = rng.Next(0, 8); e > 0; e--)
            {
                if (b.Count > 0 && rng.Next(2) == 0) b.RemoveAt(rng.Next(b.Count));
                else b.Insert(rng.Next(b.Count + 1), vocabulary[rng.Next(vocabulary.Length)]);
            }
            var oldText = a.Count == 0 ? "" : string.Join('\n', a) + "\n";
            var newText = b.Count == 0 ? "" : string.Join('\n', b) + "\n";
            var (diff, added, removed) = UnifiedDiff.Create("f", oldText, newText);
            Assert.Equal(newText, Apply(oldText, diff));
            // minimal: as many kept lines as the longest common subsequence
            Assert.Equal(a.Count - Lcs(a, b), removed);
            Assert.Equal(b.Count - Lcs(a, b), added);
        }
    }

    [Fact]
    public void ScatteredEditsInALargeFile_GiveASmallDiff_Quickly()
    {
        // 20 000 x 20 000 lines: far beyond what a quadratic table can hold, which used to end in "replace everything".
        var a = Enumerable.Range(0, 20_000).Select(i => "line " + i).ToList();
        var b = new List<string>(a);
        for (var i = 100; i < b.Count; i += 400) b[i] = "changed " + i;
        var oldText = string.Join('\n', a) + "\n";
        var newText = string.Join('\n', b) + "\n";
        var sw = Stopwatch.StartNew();
        var (diff, added, removed) = UnifiedDiff.Create("big.cs", oldText, newText);
        sw.Stop();
        Console.WriteLine($"[perf] UnifiedDiff 20k lines, 50 scattered edits: {sw.ElapsedMilliseconds} ms");
        Assert.Equal((50, 50), (added, removed));
        Assert.Equal(newText, Apply(oldText, diff));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public void CompletelyDifferentTexts_StillDiffCorrectly()
    {
        // more edits than the fast path allows: small enough for the table...
        var a = string.Join('\n', Enumerable.Range(0, 1500).Select(i => "a" + i)) + "\n";
        var b = string.Join('\n', Enumerable.Range(0, 1500).Select(i => i % 3 == 0 ? "a" + i : "b" + i)) + "\n";
        var small = UnifiedDiff.Create("f", a, b);
        Assert.Equal(b, Apply(a, small.Diff));
        Assert.Equal((1000, 1000), (small.Added, small.Removed));

        // ...and too large for it: everything is replaced
        var c = string.Join('\n', Enumerable.Range(0, 5000).Select(i => "c" + i)) + "\n";
        var d = string.Join('\n', Enumerable.Range(0, 5000).Select(i => "d" + i)) + "\n";
        var large = UnifiedDiff.Create("f", c, d);
        Assert.Equal(d, Apply(c, large.Diff));
        Assert.Equal((5000, 5000), (large.Added, large.Removed));
    }

    [Fact]
    public void MoreEditsThanTheFastPathAllows_OnSmallTexts_StillGiveTheMinimalDiff()
    {
        // 1500 lines of which every fifth survives: 2400 edits, past the 2000 the fast path keeps a trace for, while
        // 1500 x 1500 cells still fit the table. The table has to find the longest common subsequence too.
        var a = Enumerable.Range(0, 1500).Select(i => "a" + i).ToList();
        var b = Enumerable.Range(0, 1500).Select(i => i % 5 == 0 ? "a" + i : "b" + i).ToList();
        var oldText = string.Join('\n', a) + "\n";
        var newText = string.Join('\n', b) + "\n";
        var (diff, added, removed) = UnifiedDiff.Create("f", oldText, newText);
        Assert.Equal(newText, Apply(oldText, diff));
        Assert.Equal((1200, 1200), (added, removed));

        // the old text goes on after the last line of the new one, and the other way round
        var longer = oldText + "tail 1\ntail 2\n";
        var shrunk = UnifiedDiff.Create("f", longer, newText);
        Assert.Equal(newText, Apply(longer, shrunk.Diff));
        Assert.Equal((1200, 1202), (shrunk.Added, shrunk.Removed));
        var grown = UnifiedDiff.Create("f", newText, longer);
        Assert.Equal(longer, Apply(newText, grown.Diff));
        Assert.Equal((1202, 1200), (grown.Added, grown.Removed));

        // lines that repeat and move: the table must not settle for a shorter common subsequence
        var rng = new Random(77);
        var c = Enumerable.Range(0, 2600).Select(_ => "l" + rng.Next(0, 6)).ToList();
        var d = Enumerable.Range(0, 2600).Select(_ => "l" + rng.Next(0, 6)).ToList();
        var oldRepeated = string.Join('\n', c) + "\n";
        var newRepeated = string.Join('\n', d) + "\n";
        var repeated = UnifiedDiff.Create("f", oldRepeated, newRepeated);
        var common = Lcs(c, d);
        Assert.True(c.Count - common + d.Count - common > 2000, "the texts must differ by more than the fast path's limit");
        Assert.Equal(newRepeated, Apply(oldRepeated, repeated.Diff));
        Assert.Equal((d.Count - common, c.Count - common), (repeated.Added, repeated.Removed));
    }

    [Fact]
    public void ChangesFarApart_GetSeparateHunks_CloseOnesShareOne()
    {
        var lines = Enumerable.Range(1, 30).Select(i => "l" + i).ToList();
        var far = new List<string>(lines) { [1] = "X", [19] = "Y" };
        var (diff, added, removed) = UnifiedDiff.Create("A.cs", string.Join('\n', lines) + "\n", string.Join('\n', far) + "\n");
        Assert.Equal((2, 2), (added, removed));
        Assert.Equal(
            "--- a/A.cs\n+++ b/A.cs\n" +
            "@@ -1,5 +1,5 @@\n l1\n-l2\n+X\n l3\n l4\n l5\n" +
            "@@ -17,7 +17,7 @@\n l17\n l18\n l19\n-l20\n+Y\n l21\n l22\n l23\n", diff);

        // six unchanged lines between two changes are exactly two contexts: one hunk
        var close = new List<string>(lines) { [1] = "X", [8] = "Y" };
        var one = UnifiedDiff.Create("A.cs", string.Join('\n', lines) + "\n", string.Join('\n', close) + "\n");
        Assert.Single(one.Diff.Split('\n'), l => l.StartsWith("@@", StringComparison.Ordinal));
        Assert.Contains("@@ -1,12 +1,12 @@\n", one.Diff);
    }

    [Fact]
    public void LineEndingsAndAMissingFinalNewline_DoNotShowUpAsChanges()
    {
        // CRLF against LF: the same lines
        var same = UnifiedDiff.Create("A.cs", "a\r\nb\r\nc\r\n", "a\nb\nc\n");
        Assert.Equal(("", 0, 0), same);

        // a CRLF file with one changed line: no carriage return leaks into the diff
        var crlf = UnifiedDiff.Create("A.cs", "a\r\nb\r\nc\r\n", "a\r\nX\r\nc\r\n");
        Assert.Equal("--- a/A.cs\n+++ b/A.cs\n@@ -1,3 +1,3 @@\n a\n-b\n+X\n c\n", crlf.Diff);

        // no newline at the end of either text: the last line is a line like any other
        var open = UnifiedDiff.Create("A.cs", "a\nb", "a\nc");
        Assert.Equal("--- a/A.cs\n+++ b/A.cs\n@@ -1,2 +1,2 @@\n a\n-b\n+c\n", open.Diff);
        Assert.Equal((1, 1), (open.Added, open.Removed));
    }

    [Fact]
    public void EmptyOldOrNewText_IsAllAddedOrAllRemoved()
    {
        var created = UnifiedDiff.Create("A.cs", "", "a\nb\n");
        Assert.Equal(("--- a/A.cs\n+++ b/A.cs\n@@ -0,0 +1,2 @@\n+a\n+b\n", 2, 0), created);
        var emptied = UnifiedDiff.Create("A.cs", "a\nb\n", "");
        Assert.Equal(("--- a/A.cs\n+++ b/A.cs\n@@ -1,2 +0,0 @@\n-a\n-b\n", 0, 2), emptied);

        // one line: no count; a file that does not exist yet comes from /dev/null
        var single = UnifiedDiff.Create("A.cs", null, "a\n");
        Assert.Equal(("--- /dev/null\n+++ b/A.cs\n@@ -0,0 +1 @@\n+a\n", 1, 0), single);
    }

    private static int Lcs(List<string> a, List<string> b)
    {
        var t = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                t[i, j] = a[i] == b[j] ? t[i + 1, j + 1] + 1 : Math.Max(t[i + 1, j], t[i, j + 1]);
        return t[0, 0];
    }
}
