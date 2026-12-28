using System.Text;
using Ass.Application.Models;

namespace Ass.Agent.Tools;

internal static partial class ToolOutput
{
    /// <summary>
    /// Size limit of one hit's source. Three of them, the call sites and a default list of one-line hits stay below <see cref="MaxChars"/>,
    /// and the best hit is complete even in a sub-agent's result, which is cut to half of that.
    /// </summary>
    private const int MaxHitSourceChars = 2_400;
    private const int MaxHitLineChars = 180;
    private const int MaxProjectsShown = 8;

    /// <summary>Result of search_code. What helps to narrow the search comes first, then the hits in rank order, so a cut only loses the least relevant ones.</summary>
    public static string CodeSearch(CodeSearchResult r)
    {
        var sb = new StringBuilder();
        if (r.Hits.Count == 0) return NoCodeFound(r);

        sb.Append(r.TotalMatches > r.Hits.Count ? $"Showing {r.Hits.Count} of {r.TotalMatches} matching declarations" : $"{r.TotalMatches} matching declaration(s)");
        if (r.TotalMatches > r.Hits.Count) sb.Append($" ({r.FullMatches} match every known term). {(r.FullMatches > r.Hits.Count ? "Matching every term, by project" : "By project")}: {Distribution(r.Projects)}. Narrow with path or kind");
        sb.Append('.');
        if (r.UnknownTerms.Count > 0) sb.Append($" Not found anywhere: {string.Join(", ", r.UnknownTerms)}.");

        var n = 0;
        var inList = false;
        foreach (var h in r.Hits)
        {
            n++;
            // The signature shows the kind, so it is not repeated.
            var head = $"{n}. {h.Path}:{h.StartLine}-{h.EndLine} {(h.Container.Length > 0 ? h.Container + ": " : "")}{h.Signature} [{h.Reason}]";
            if (h.Source is null)
            {
                sb.Append(inList ? "\n" : "\n\n").Append(head);
                inList = true;
                continue;
            }
            sb.Append("\n\n").Append(head);
            if (h.Usage is { } u)
            {
                if (u.ImplementationCount > 0) Sites(sb, $"implementations/overrides: {u.ImplementationCount}", u.Implementations, u.ImplementationCount);
                Sites(sb, $"references: {u.ReferenceCount}", u.References, u.ReferenceCount);
            }
            Source(sb, h, h.Source);
        }
        return Bound(sb.ToString(), hint: "lower max_results or narrow with path or kind");
    }

    private static string NoCodeFound(CodeSearchResult r)
    {
        if (r.FilesInScope == 0) return "No C# files to search in this scope. search_code only covers C#; use glob or grep for other files.";
        var sb = new StringBuilder($"No matching declarations in {r.FilesInScope} C# file(s).");
        if (r.UnknownTerms.Count > 0) sb.Append($" Not found anywhere in the C# code: {string.Join(", ", r.UnknownTerms)}.");
        sb.Append(r.OutsideMatches > 0
            ? $" {r.OutsideMatches} declaration(s) match outside the requested path or kind, by project: {Distribution(r.Projects)}. Widen path or drop kind."
            : " Try synonyms or the words the code itself would use (e.g. 'fetch, load, read' or 'login, sign in, authenticate'), or grep for text outside C# files.");
        return sb.ToString();
    }

    private static string Distribution(IReadOnlyList<CodeSearchProject> projects) =>
        string.Join(", ", projects.Take(MaxProjectsShown).Select(p => $"{p.Name} {p.Matches}"))
        + (projects.Count > MaxProjectsShown ? $", {projects.Count - MaxProjectsShown} more project(s) {projects.Skip(MaxProjectsShown).Sum(p => p.Matches)}" : "");

    private static void Sites(StringBuilder sb, string title, IReadOnlyList<CodeSearchSite> sites, int total)
    {
        sb.Append("\n  ").Append(title);
        if (sites.Count < total && sites.Count > 0) sb.Append(", e.g.");
        foreach (var s in sites) sb.Append($"\n    {s.Path}:{s.Line}: {Clip(s.Text, 140)}");
    }

    private static void Source(StringBuilder sb, CodeSearchHit h, CodeSearchSource source)
    {
        var used = 0;
        var shown = 0;
        foreach (var raw in source.Lines)
        {
            var line = $"\n{h.StartLine + shown}\t{Clip(raw, MaxHitLineChars)}";
            if (shown > 0 && used + line.Length > MaxHitSourceChars) break;
            sb.Append(line);
            used += line.Length;
            shown++;
        }
        var next = h.StartLine + shown;
        if ((source.Cut || shown < source.Lines.Count) && next <= h.EndLine) sb.Append($"\n[cut: lines {next}-{h.EndLine} not shown; read_file with offset_line={next}]");
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "...";
}
