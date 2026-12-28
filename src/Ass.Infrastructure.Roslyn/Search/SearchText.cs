using System.Globalization;
using System.Text;

namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>Turns identifiers and prose into the terms of the code index. Queries go through the same steps, so both sides always meet.</summary>
internal static class SearchText
{
    /// <summary>Longer "words" are data (base64, hashes), not something anybody searches for.</summary>
    private const int MaxWordLength = 64;

    /// <summary>
    /// The words of an identifier or a text, as written: split at everything that is not a letter or digit, between lower and upper case,
    /// before the last capital of an acronym (HTTPServer: HTTP, Server) and between letters and digits (Sha256: Sha, 256).
    /// </summary>
    public static void Split(ReadOnlySpan<char> text, List<string> into)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var end = i == text.Length || !char.IsLetterOrDigit(text[i]);
            if (start >= 0 && (end || IsBoundary(text, i)))
            {
                if (i - start <= MaxWordLength) into.Add(text[start..i].ToString());
                start = -1;
            }
            if (!end && start < 0) start = i;
        }
    }

    public static List<string> Split(string text)
    {
        var words = new List<string>();
        Split(text, words);
        return words;
    }

    /// <summary>Between two letters or digits: does a new word start at <paramref name="i"/>?</summary>
    private static bool IsBoundary(ReadOnlySpan<char> s, int i)
    {
        char previous = s[i - 1], current = s[i];
        if (char.IsDigit(previous) != char.IsDigit(current)) return true;
        if (!char.IsUpper(current)) return false;
        return !char.IsUpper(previous) || (i + 1 < s.Length && char.IsLower(s[i + 1]));
    }

    /// <summary>Lower case, without diacritics (including Polish ł, which has no decomposition).</summary>
    public static string Normalize(string s)
    {
        s = s.ToLowerInvariant();
        if (Ascii.IsValid(s)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Replace('ł', 'l').Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>
    /// Folds the common English endings of a normalized word, so that validate, validates, validated, validating, validation and validator
    /// are one term. The result is a key, not a word. Lighter than cutting at a fixed length, which would merge interface with internal.
    /// </summary>
    public static string Stem(string word)
    {
        var w = word;
        if (w.Length < 4 || char.IsDigit(w[0])) return w;
        if (w.EndsWith("ies", StringComparison.Ordinal) && w.Length > 4) w = w[..^3] + "y";
        else if (w.EndsWith("sses", StringComparison.Ordinal)) w = w[..^2];
        else if (w[^1] == 's' && w[^2] is not ('s' or 'u' or 'i')) w = w[..^1];

        if (w.EndsWith("ied", StringComparison.Ordinal) && w.Length > 4) return w[..^3] + "y";
        if (w.EndsWith("llation", StringComparison.Ordinal) && w.Length > 9) w = w[..^6];   // cancellation, installation
        // Until nothing is left to take: rendering is render with an ending, and render has one itself.
        while (Array.Find(Endings, e => w.Length - e.Length >= 4 && w.EndsWith(e, StringComparison.Ordinal)) is { } ending) w = w[..^ending.Length];
        if (w.Length > 3 && w[^1] == 'e') w = w[..^1];
        // running/run, mapped/map, cancelled/cancel
        if (w.Length > 3 && w[^1] == w[^2] && w[^1] is not ('s' or 'a' or 'e' or 'i' or 'o' or 'u')) w = w[..^1];
        return w;
    }

    private static readonly string[] Endings = ["ing", "ion", "ed", "er", "or"];

    /// <summary>Key of a whole identifier (or of two neighbouring words of one), kept apart from the word terms by its prefix.</summary>
    public static string WholeKey(string normalized) => "=" + normalized;
}

/// <summary>Numbers the terms, so postings are integers. Terms of code that is gone stay; they only cost their few bytes.</summary>
internal sealed class TermTable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _ids = new(StringComparer.Ordinal);
    private int _next;

    public int Id(string term) => _ids.TryGetValue(term, out var id) ? id : _ids.GetOrAdd(term, _ => Interlocked.Increment(ref _next));

    public int? Find(string term) => _ids.TryGetValue(term, out var id) ? id : null;

    /// <summary>Word terms starting with the prefix (never whole identifiers), shortest first.</summary>
    public IReadOnlyList<int> WithPrefix(string prefix, int max) =>
        _ids.Where(t => t.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(t => t.Key.Length).ThenBy(t => t.Key, StringComparer.Ordinal).Take(max).Select(t => t.Value).ToList();
}
