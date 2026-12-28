namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>One idea of the query and the index terms that stand for it, each with a weight (below 1 for a guess).</summary>
internal sealed record Concept(string Display, IReadOnlyList<(int Term, float Weight)> Terms, bool IsTestWord);

/// <summary>
/// The query as concepts. Every word is one; an identifier gives one per part ("OrderService": order, service), and code that has the
/// identifier itself matches all of its parts at once. The same idea written twice (retry, retries) counts once.
/// </summary>
internal sealed record SearchQuery(IReadOnlyList<Concept> Concepts, IReadOnlyList<string> Unknown)
{
    /// <summary>Limit of the bit set that says which concepts a declaration matches.</summary>
    public const int MaxConcepts = 24;
    private const int MaxPrefixTerms = 20;
    private const float PrefixWeight = 0.6f;

    /// <summary>Words of a question rather than of the code. Dropped unless nothing else is left.</summary>
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "the", "an", "of", "in", "is", "are", "to", "for", "and", "or", "that", "this", "where", "which", "what", "how", "when", "who", "does", "do", "with",
        "by", "on", "at", "it", "be", "as", "from", "code", "find", "handles", "responsible",
    };

    public static SearchQuery Parse(string query, TermTable terms)
    {
        var words = new List<string>();
        foreach (var raw in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            foreach (var word in raw.Split([',', ';', '|', '/', '.', ':', '(', ')', '<', '>', '"', '\''], StringSplitOptions.RemoveEmptyEntries))
                if (word.Any(char.IsLetterOrDigit)) words.Add(word);
        var meaningful = words.Where(w => !Stopwords.Contains(SearchText.Normalize(w))).ToList();
        if (meaningful.Count > 0) words = meaningful;

        var found = new List<(string Key, string Display, HashSet<string> Terms)>();
        foreach (var word in words)
        {
            var parts = SearchText.Split(word).Select(SearchText.Normalize).ToList();
            var whole = string.Concat(parts);
            var usable = parts.Where(p => p.Length > 1).ToList();
            if (usable.Count == 0) usable = [whole];
            foreach (var part in usable)
            {
                var key = SearchText.Stem(part);
                var at = found.FindIndex(f => f.Key == key);
                if (at < 0)
                {
                    if (found.Count >= MaxConcepts) break;
                    found.Add((key, part, [key]));
                    at = found.Count - 1;
                }
                // "TimeOut" also means the single word timeout, and "timeout" the identifier TimeOut.
                found[at].Terms.Add(SearchText.WholeKey(whole));
                found[at].Terms.Add(SearchText.Stem(whole));
            }
        }

        var concepts = new List<Concept>();
        var unknown = new List<string>();
        foreach (var (key, display, keys) in found)
        {
            var ids = keys.Select(terms.Find).Where(id => id is not null).Select(id => (id!.Value, 1f)).ToList();
            // Abbreviations: "auth" where the code only says authentication and authorize.
            var guessed = ids.Count == 0 && key.Length >= 3 ? terms.WithPrefix(key, MaxPrefixTerms) : [];
            if (guessed.Count > 0) ids = guessed.Select(id => (id, PrefixWeight)).ToList();
            if (ids.Count == 0) unknown.Add(display);
            else concepts.Add(new Concept(guessed.Count > 0 ? display + "*" : display, ids, key == "test"));
        }
        return new SearchQuery(concepts, unknown);
    }
}
