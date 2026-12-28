using System.Numerics;

namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>A scored declaration and, per concept, the fields it was found in.</summary>
internal sealed record RankedHit(IndexedFile File, Declaration Declaration, double Score, TermField[] Fields);

internal sealed record Ranking(IReadOnlyList<RankedHit> Hits, int Total, int Full, IReadOnlyList<(string Project, int Matches)> Projects, IReadOnlyList<Concept> Concepts,
    IReadOnlyList<string> Unknown, int Outside);

/// <summary>
/// BM25 over fields: each concept gives a saturating score from where it occurs (name far above body), weighted by how rare it is, and the
/// sum is raised for declarations that cover more of the query. Rarity is counted over the whole workspace, so a path filter does not
/// change the order of what it lets through.
/// </summary>
internal static class Ranker
{
    private const double NameWeight = 8, WholeNameWeight = 10, ContainerWeight = 2.5, SignatureWeight = 2.5, DocWeight = 3, TextWeight = 2, BodyWeight = 0.8, PathWeight = 1;
    /// <summary>High on purpose: with the usual 1.2 a single mention in a body would already be worth half as much as the name.</summary>
    private const double Saturation = 4;
    private const double TypicalBodyLength = 60;
    private const double TestFactor = 0.5;

    private readonly record struct Match(int Declaration, int Concept, TermField Fields, int Count, float Weight);

    private sealed record FileMatches(IndexedFile File, List<Match> Matches, bool InScope);

    public static Ranking Rank(IReadOnlyList<IndexedFile> files, SearchQuery query, Func<IndexedFile, bool> inScope, Func<Declaration, bool> ofKind, int max, CancellationToken ct)
    {
        var concepts = query.Concepts;
        var frequency = new int[concepts.Count];
        var declarations = 0L;
        var found = new List<FileMatches>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            declarations += file.Index.Declarations.Length;
            if (Collect(file.Index, concepts, frequency) is { Count: > 0 } matches) found.Add(new FileMatches(file, matches, inScope(file)));
        }

        // A concept can be known to the term table and still be gone from the code, or never belong to a declaration.
        var present = Enumerable.Range(0, concepts.Count).Where(c => frequency[c] > 0).ToList();
        var unknown = query.Unknown.Concat(concepts.Where((_, c) => frequency[c] == 0).Select(c => c.Display.TrimEnd('*'))).ToList();
        var rarity = frequency.Select(n => n == 0 ? 0 : Math.Log(1 + (declarations - n + 0.5) / (n + 0.5))).ToArray();
        var totalRarity = rarity.Sum();
        var wantsTests = concepts.Any(c => c.IsTestWord);

        var candidates = new List<(double Score, FileMatches File, int Declaration, bool Full)>();
        var outside = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in found)
        {
            ct.ThrowIfCancellationRequested();
            var scores = new Dictionary<int, (double Sum, double Covered, uint Concepts)>();
            foreach (var m in f.Matches)
            {
                var s = scores.GetValueOrDefault(m.Declaration);
                scores[m.Declaration] = (s.Sum + rarity[m.Concept] * Weigh(m, f.File.Index.Declarations[m.Declaration]), s.Covered + rarity[m.Concept], s.Concepts | 1u << m.Concept);
            }
            foreach (var (ordinal, s) in scores)
            {
                var d = f.File.Index.Declarations[ordinal];
                if (!f.InScope || !ofKind(d)) { outside[f.File.Project] = outside.GetValueOrDefault(f.File.Project) + 1; continue; }
                var score = s.Sum * (0.4 + 0.6 * s.Covered / totalRarity) * KindFactor(d.Kind) * (f.File.Index.IsTest && !wantsTests ? TestFactor : 1);
                candidates.Add((score, f, ordinal, BitOperations.PopCount(s.Concepts) == present.Count));
            }
        }

        var hits = candidates.OrderByDescending(c => c.Score).ThenBy(c => c.File.File.Path, StringComparer.Ordinal).ThenBy(c => c.Declaration).Take(max).Select(c =>
        {
            var fields = new TermField[concepts.Count];
            foreach (var m in c.File.Matches) if (m.Declaration == c.Declaration) fields[m.Concept] = m.Fields;
            return new RankedHit(c.File.File, c.File.File.Index.Declarations[c.Declaration], c.Score, fields);
        }).ToList();
        var full = candidates.Count(c => c.Full);
        var counted = candidates.Count == 0 ? outside.Select(p => (Project: p.Key, Matches: p.Value))
            : candidates.Where(c => c.Full || full <= max).GroupBy(c => c.File.File.Project).Select(g => (Project: g.Key, Matches: g.Count()));
        var projects = counted.OrderByDescending(p => p.Matches).ThenBy(p => p.Project, StringComparer.Ordinal).ToList();
        return new Ranking(hits, candidates.Count, full, projects, concepts, unknown, outside.Values.Sum());
    }

    /// <summary>One match per concept and declaration of the file; counts them into <paramref name="frequency"/>.</summary>
    private static List<Match>? Collect(FileIndex index, IReadOnlyList<Concept> concepts, int[] frequency)
    {
        Dictionary<(int Declaration, int Concept), Match>? merged = null;
        var inPath = 0u;
        for (var c = 0; c < concepts.Count; c++)
        {
            foreach (var (term, weight) in concepts[c].Terms)
            {
                foreach (var p in index.Find(term))
                {
                    merged ??= [];
                    var d = (int)(p >> 16);
                    var old = merged.GetValueOrDefault((d, c));
                    merged[(d, c)] = new Match(d, c, old.Fields | (TermField)(byte)(p >> 8), Math.Max(old.Count, (int)(p & 0xFF)), Math.Max(old.Weight, weight));
                }
                if (index.PathTerms.AsSpan().Contains(term)) inPath |= 1u << c;
            }
        }
        if (inPath != 0)
        {
            // The path supports what matches already. Alone it only counts for types: "persistence" should list the types of that folder,
            // not every member in it.
            merged ??= [];
            var supported = merged.Keys.Select(k => k.Declaration).ToHashSet();
            for (var d = 0; d < index.Declarations.Length; d++) if (index.Declarations[d].IsType) supported.Add(d);
            for (var c = 0; c < concepts.Count; c++)
            {
                if ((inPath & 1u << c) == 0) continue;
                foreach (var d in supported) merged[(d, c)] = merged.TryGetValue((d, c), out var m) ? m with { Fields = m.Fields | TermField.Path } : new Match(d, c, TermField.Path, 0, 1);
            }
        }
        if (merged is null) return null;
        foreach (var (_, c) in merged.Keys) frequency[c]++;
        return [.. merged.Values];
    }

    private static double Weigh(Match m, Declaration d)
    {
        double w = 0;
        if (m.Fields.HasFlag(TermField.Name)) w += NameWeight / (0.5 + 0.25 * d.NameWords);
        if (m.Fields.HasFlag(TermField.WholeName)) w += WholeNameWeight;
        if (m.Fields.HasFlag(TermField.Container)) w += ContainerWeight;
        if (m.Fields.HasFlag(TermField.Signature)) w += SignatureWeight;
        if (m.Fields.HasFlag(TermField.Doc)) w += DocWeight;
        if (m.Fields.HasFlag(TermField.Text)) w += TextWeight;
        if (m.Fields.HasFlag(TermField.Path)) w += PathWeight;
        if (m.Count > 0) w += BodyWeight * Math.Min(m.Count, 8) / (0.4 + 0.6 * d.BodyLength / TypicalBodyLength);
        w *= m.Weight;
        return w / (w + Saturation);
    }

    /// <summary>With the same words, code that does something is a better place to start than the data it uses.</summary>
    private static double KindFactor(string kind) => kind switch { "field" => 0.75, "constructor" => 0.85, "property" or "event" => 0.9, _ => 1 };
}
