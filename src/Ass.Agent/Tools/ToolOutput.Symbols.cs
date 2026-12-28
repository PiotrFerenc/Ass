using System.Text;
using Ass.Application.Models;

namespace Ass.Agent.Tools;

/// <summary>
/// Results of find_symbols and find_references. Both can match thousands of places, so the text is planned instead of cut: counts and
/// places to narrow to first, then the best entries. The lists stay under <see cref="ListChars"/>, so they survive the smaller limit of
/// a sub-agent (SubAgentProfile.MaxToolResultChars) in one piece.
/// </summary>
internal static partial class ToolOutput
{
    private const int ListChars = 5_500;
    /// <summary>With source requested the list is only the index to it.</summary>
    private const int ListCharsWithCode = 2_500;
    private const int MaxEntryChars = 240;
    private const int PlainReferences = 30;
    private const int MaxPlaces = 15;

    public static string SymbolSearch(IReadOnlyList<SymbolMatches> groups, SymbolSearch search)
    {
        // The space is dealt out from the smallest result up: a name with few matches takes what it needs, and what it leaves goes to the
        // broad ones. So "Get, OrderService" shows OrderService completely, whatever "Get" matches.
        var left = search.IncludeCode ? ListCharsWithCode : ListChars;
        var texts = new string[groups.Count];
        var waiting = groups.Count;
        foreach (var i in Enumerable.Range(0, groups.Count).OrderBy(i => groups[i].Total))
        {
            texts[i] = Matches(groups[i], search, left / waiting--, groups.Count);
            left = Math.Max(0, left - texts[i].Length - 1);
        }
        var sb = new StringBuilder(string.Join('\n', texts));

        foreach (var snippet in groups.SelectMany(g => g.Hits).Select(h => h.Code).OfType<SourceSnippet>())
            if (!AppendSnippet(sb, snippet)) break;
        return Bound(sb.ToString());
    }

    private static string Matches(SymbolMatches m, SymbolSearch search, int budget, int names)
    {
        var maxPlaces = names == 1 ? MaxPlaces : names <= 3 ? 5 : 3;
        if (m.Total == 0)
        {
            var none = $"No symbols found for '{m.Name}'";
            if (m.Unfiltered == 0) return none + ".";
            var filters = (search.Kind is null ? "" : $" with kind={search.Kind}") + (search.Path is null ? "" : $" in {search.Path}");
            return $"{none}{filters}; without the filter {m.Unfiltered}: {Places(m.Where, maxPlaces)}";
        }

        // Signatures are worth their space only when nothing has to be left out for them.
        var heading = names == 1 ? "" : $"{m.Name}: {m.Total} match{(m.Total == 1 ? "" : "es")}\n";
        var entries = m.Hits.Select(h => Entry(h.Symbol)).ToList();
        if (heading.Length + entries.Sum(e => e.Length + 1) > budget) entries = m.Hits.Select(h => Entry(h.Symbol with { Signature = null })).ToList();
        if (entries.Count == m.Total && heading.Length + entries.Sum(e => e.Length + 1) <= budget) return heading + string.Join('\n', entries);

        var where = $"In {Places(m.Where, maxPlaces)}\nNarrow with path, kind or a longer name.";
        var room = budget - where.Length - m.Name.Length - 50;
        var shown = 0;
        for (var used = 0; shown < entries.Count && (shown == 0 || used + entries[shown].Length + 1 <= room); shown++) used += entries[shown].Length + 1;
        return $"{m.Name}: {m.Total} matches, the best {shown} shown. {where}\n{string.Join('\n', entries.Take(shown))}";
    }

    private static string Entry(SymbolInfo s)
    {
        // The signature of a type is just its name again.
        var text = Symbol(s.Signature == s.Name ? s with { Signature = null } : s);
        return text.Length <= MaxEntryChars ? text : text[..MaxEntryChars] + "...";
    }

    private static string Places(Distribution d, int max)
    {
        static string List(IReadOnlyList<PathCount> counts, int max) =>
            string.Join(", ", counts.Take(max).Select(c => $"{c.Path} {c.Count}"))
            + (counts.Count > max ? $", {counts.Count - max} more with {counts.Skip(max).Sum(c => c.Count)}" : "");
        return List(d.Projects, max) + (d.Places.Count > 1 ? $" ({List(d.Places, max)})" : "");
    }

    /// <summary>Appends numbered source lines like <see cref="File"/>; says where to continue when the declaration goes on. False when there is no room left.</summary>
    private static bool AppendSnippet(StringBuilder sb, SourceSnippet s)
    {
        const int noteReserve = 100;
        var room = MaxChars - sb.Length - noteReserve;
        var text = new StringBuilder($"\n\n{s.Path}:{s.StartLine}-{s.EndLine}");
        var shown = 0;
        for (; shown < s.Lines.Count; shown++)
        {
            var line = $"\n{s.StartLine + shown}\t{s.Lines[shown]}";
            if (text.Length + line.Length > room) break;
            text.Append(line);
        }
        if (shown == 0) return false;
        var next = s.StartLine + shown;
        if (next <= s.EndLine) text.Append($"\n[cut: {s.EndLine - next + 1} more lines; continue with read_file offset_line={next}]");
        sb.Append(text);
        return true;
    }

    public static string References(ReferenceList refs, string? within)
    {
        if (refs.Total == 0)
        {
            return refs.Unfiltered == 0 ? "No references found."
                : $"No references of {refs.Symbol} in {within}; elsewhere {refs.Unfiltered}: {Places(refs.Where, MaxPlaces)}";
        }

        var summary = $"{refs.Total} references of {refs.Symbol}{(within is null ? "" : $" in {within}")}: {Places(refs.Where, MaxPlaces)}\n";
        if (refs.Items.Count == refs.Total)
        {
            var all = ReferenceLines(refs.Items, int.MaxValue);
            if (refs.Total <= PlainReferences && all.Length <= ListChars) return all;
            if (summary.Length + all.Length <= MaxChars) return summary + all;
        }

        // Any prefix of the items is a fair sample (see ReferenceList); only the display is by file.
        var room = ListChars - summary.Length - 120;
        var shown = 0;
        for (var used = 0; shown < refs.Items.Count && (shown == 0 || used + ReferenceLine(refs.Items[shown], MaxEntryChars).Length + 1 <= room); shown++)
            used += ReferenceLine(refs.Items[shown], MaxEntryChars).Length + 1;
        return $"{summary}Sample of {shown}, spread over projects and files; list one place completely with within=<directory, file or .csproj>:\n"
            + ReferenceLines(refs.Items.Take(shown), MaxEntryChars);
    }

    private static string ReferenceLines(IEnumerable<ReferenceInfo> refs, int maxLine) => string.Join('\n', refs
        .OrderBy(r => r.Location.Path, StringComparer.Ordinal).ThenBy(r => r.Location.Line).ThenBy(r => r.Location.Column).Select(r => ReferenceLine(r, maxLine)));

    private static string ReferenceLine(ReferenceInfo r, int max)
    {
        var line = $"{Location(r.Location)}: {r.LineText.Trim()}";
        return line.Length <= max ? line : line[..max] + "...";
    }
}
