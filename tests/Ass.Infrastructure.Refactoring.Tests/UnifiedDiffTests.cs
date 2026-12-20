using System.Diagnostics;
using Ass.Infrastructure.Refactoring.Internal;

namespace Ass.Infrastructure.Refactoring.Tests;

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
                var start = int.Parse(line.Split(' ')[1].TrimStart('-').Split(',')[0]);
                var target = start - 1; // the start is always "lines before the hunk + 1", also for an empty old range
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
        for (var round = 0; round < 300; round++)
        {
            var a = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => "l" + rng.Next(0, 6)).ToList();
            var b = new List<string>(a);
            for (var e = rng.Next(0, 8); e > 0; e--)
            {
                if (b.Count > 0 && rng.Next(2) == 0) b.RemoveAt(rng.Next(b.Count));
                else b.Insert(rng.Next(b.Count + 1), "l" + rng.Next(0, 6));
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

    private static int Lcs(List<string> a, List<string> b)
    {
        var t = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                t[i, j] = a[i] == b[j] ? t[i + 1, j + 1] + 1 : Math.Max(t[i + 1, j], t[i, j + 1]);
        return t[0, 0];
    }
}
