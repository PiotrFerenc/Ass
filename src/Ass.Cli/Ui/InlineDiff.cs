namespace Ass.Cli.Ui;

/// <summary>Finds the words that differ between a removed line and the added line that replaced it.</summary>
internal static class InlineDiff
{
    /// <summary>Longer lines (minified files, data) are not compared.</summary>
    public const int MaxLength = 2_000;
    /// <summary>Largest comparison table; a changed middle part beyond it is marked as a whole.</summary>
    private const int MaxCells = 40_000;
    /// <summary>Below this share of common text the lines have nothing to do with each other and marks would only be noise.</summary>
    private const double MinSimilarity = 0.5;

    /// <summary>The changed parts of both lines, null when the lines are equal, too long or too different.</summary>
    public static (List<(int Start, int End)> Old, List<(int Start, int End)> New)? Compare(string oldLine, string newLine)
    {
        if (oldLine.Length > MaxLength || newLine.Length > MaxLength || oldLine == newLine) return null;
        var a = Words(oldLine);
        var b = Words(newLine);
        bool Same(int i, int j) => oldLine.AsSpan(a[i].Start, a[i].End - a[i].Start).SequenceEqual(newLine.AsSpan(b[j].Start, b[j].End - b[j].Start));

        var prefix = 0;
        while (prefix < a.Count && prefix < b.Count && Same(prefix, prefix)) prefix++;
        var suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && Same(a.Count - 1 - suffix, b.Count - 1 - suffix)) suffix++;

        var keepA = new bool[a.Count];
        var keepB = new bool[b.Count];
        for (var i = 0; i < prefix; i++) keepA[i] = keepB[i] = true;
        for (var i = 1; i <= suffix; i++) keepA[^i] = keepB[^i] = true;

        int n = a.Count - prefix - suffix, m = b.Count - prefix - suffix;
        if (n > 0 && m > 0 && (long)n * m <= MaxCells)
        {
            var common = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    common[i, j] = Same(prefix + i, prefix + j) ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            for (int i = 0, j = 0; i < n && j < m;)
            {
                if (Same(prefix + i, prefix + j)) { keepA[prefix + i++] = true; keepB[prefix + j++] = true; }
                else if (common[i + 1, j] >= common[i, j + 1]) i++;
                else j++;
            }
        }

        var shared = 2.0 * Letters(oldLine, a, keepA);
        var all = Letters(oldLine, a, null) + Letters(newLine, b, null);
        return shared < MinSimilarity * all ? null : (Changed(oldLine, a, keepA), Changed(newLine, b, keepB));
    }

    /// <summary>Runs of word characters, runs of white space, and every other character on its own.</summary>
    private static List<(int Start, int End)> Words(string line)
    {
        var words = new List<(int, int)>();
        for (var i = 0; i < line.Length;)
        {
            var start = i++;
            var kind = KindOf(line[start]);
            if (kind != 0) while (i < line.Length && KindOf(line[i]) == kind) i++;
            words.Add((start, i));
        }
        return words;

        // Everything beyond ASCII counts as a word character, which also keeps surrogate pairs and combining marks together.
        static int KindOf(char c) => char.IsWhiteSpace(c) ? 1 : char.IsAsciiLetterOrDigit(c) || c == '_' || c > 127 ? 2 : 0;
    }

    private static int Letters(string line, List<(int Start, int End)> words, bool[]? only)
    {
        var count = 0;
        for (var i = 0; i < words.Count; i++)
            if ((only is null || only[i]) && !char.IsWhiteSpace(line[words[i].Start])) count += words[i].End - words[i].Start;
        return count;
    }

    /// <summary>The words that are not kept, joined across the white space between them.</summary>
    private static List<(int Start, int End)> Changed(string line, List<(int Start, int End)> words, bool[] keep)
    {
        var ranges = new List<(int Start, int End)>();
        for (var i = 0; i < words.Count; i++)
        {
            if (keep[i]) continue;
            if (ranges.Count > 0 && line.AsSpan(ranges[^1].End, words[i].Start - ranges[^1].End).IsWhiteSpace()) ranges[^1] = (ranges[^1].Start, words[i].End);
            else ranges.Add(words[i]);
        }
        return ranges;
    }
}
