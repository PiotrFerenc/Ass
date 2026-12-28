using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Code;

/// <summary>Read-only: compact map of the solution (projects, files, top-level types and key member signatures) within a size budget.</summary>
public sealed record GetRepoMapQuery(string? Path = null, string? Focus = null, int MaxChars = RepoMapRenderer.DefaultMaxChars)
    : IRequest<Result<string>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NoNul(Path, nameof(Path)), Guard.NoNul(Focus, nameof(Focus)),
        MaxChars < RepoMapRenderer.MinMaxChars || MaxChars > RepoMapRenderer.HardMaxChars
            ? Error.Of(Guard.InvalidCode, $"'max_chars' must be between {RepoMapRenderer.MinMaxChars} and {RepoMapRenderer.HardMaxChars}.") : null);
}

internal sealed class GetRepoMapHandler(IRepoMapSource source) : IRequestHandler<GetRepoMapQuery, Result<string>>
{
    public async ValueTask<Result<string>> Handle(GetRepoMapQuery r, CancellationToken ct)
    {
        var map = await source.GetAsync(ct);
        return map.IsFailure ? Result<string>.Fail(map.Error!) : Result<string>.Ok(RepoMapRenderer.Render(map.Value, r.Path, r.Focus, r.MaxChars));
    }
}

/// <summary>
/// Ranks files and renders the map as plain text that never exceeds the character budget. Two levels: when the project headers would use
/// up the budget, a call without path and focus gets the project overview, and one with them spends the budget on the matching files.
/// </summary>
public static class RepoMapRenderer
{
    public const int DefaultMaxChars = 6000, MinMaxChars = 500, HardMaxChars = 30_000;
    private const int MaxMembersShown = 25;
    /// <summary>Share of the budget the project headers may take before the map switches to its two levels (and then: the full headers).</summary>
    private const int HeaderShare = 3;
    private const int MaxReferencesShown = 4;

    public static string Render(RepoMap map, string? path, string? focus, int maxChars)
    {
        maxChars = Math.Clamp(maxChars, MinMaxChars, HardMaxChars);
        var prefix = NormalizePath(path);
        var words = (focus ?? "").Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant()).Distinct().ToArray();

        var projects = map.Projects
            .Select(p => (Project: p, Files: p.Files.Where(f => prefix.Length == 0 || UnderPath(f.Path, prefix) || SameFile(p.Path, prefix)).ToList()))
            .Where(x => prefix.Length == 0 || x.Files.Count > 0 || UnderPath(x.Project.Path, prefix))
            .ToList();
        if (projects.Count == 0) return $"No projects or files match path '{path}'.";

        var totalFiles = projects.Sum(x => x.Files.Count);
        var totalTypes = projects.Sum(x => x.Files.Sum(f => f.Types.Count));
        if (IsTooBig(projects, maxChars)) return RenderLarge(projects, words, prefix.Length > 0, maxChars);

        var sb = new StringBuilder();
        sb.AppendLine($"Repo map: {projects.Count} project(s), {totalFiles} file(s), {totalTypes} type(s)" + (words.Length > 0 ? $"; focus: {string.Join(", ", words)}" : ""));
        var budget = maxChars - sb.Length - 120; // reserve room for the omission note

        // Project headers always come first (short); files are then admitted by rank until the budget is used up.
        var headers = projects.ToDictionary(x => x.Project, x => ProjectHeader(x.Project));
        foreach (var h in headers.Values) budget -= h.Length + 1;

        var ranked = projects
            .SelectMany(x => x.Files.Select(f => (Project: x.Project, File: f, Score: Score(f, words))))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.File.Types.Count)
            .ThenBy(x => x.File.Path, StringComparer.Ordinal)
            .ToList();

        var chosen = new Dictionary<RepoMapFile, string>();
        var full = 0;
        foreach (var x in ranked)
        {
            if (budget < MinBlockLength + 1) break;                    // nothing can fit any more
            if (CompactLength(x.File) + 1 > budget) continue;          // not even the short form fits (the detailed one is never shorter)
            // Keep the detailed form only for the best-ranked files; the long tail is shown as type names only.
            // Each form is rendered only when it can still be chosen.
            string? pick = null;
            if (full < 40)
            {
                var block = FileBlock(x.File, withMembers: true);
                if (block.Length + 1 <= budget) { pick = block; full++; }
            }
            pick ??= FileBlock(x.File, withMembers: false);
            chosen[x.File] = pick;
            budget -= pick.Length + 1;
        }

        var rankedByProject = ranked.ToLookup(x => x.Project, x => x.File);   // grouped once; keeps the rank order inside a project
        foreach (var (project, _) in projects)
        {
            sb.AppendLine(headers[project]);
            foreach (var f in rankedByProject[project])
                if (chosen.TryGetValue(f, out var block)) sb.AppendLine(block);
        }

        var omitted = totalFiles - chosen.Count;
        if (omitted > 0)
            sb.AppendLine($"[{omitted} more file(s) omitted by the {maxChars}-char budget; narrow with 'path', rank with 'focus' or raise max_chars]");
        return Fit(sb.ToString().TrimEnd(), maxChars);
    }

    private static string Fit(string text, int maxChars) => text.Length <= maxChars ? text : text[..(maxChars - 40)] + "\n[map truncated to fit max_chars]";

    /// <summary>True when the headers would crowd out the files: they need more than their share and not everything fits anyway.</summary>
    private static bool IsTooBig(IReadOnlyList<(RepoMapProject Project, List<RepoMapFile> Files)> projects, int maxChars)
    {
        var headers = projects.Sum(x => ProjectHeader(x.Project).Length + 1);
        return headers > maxChars / HeaderShare && headers + projects.Sum(x => x.Files.Sum(f => CompactLength(f) + 1)) > maxChars - 250;
    }

    private static string RenderLarge(IReadOnlyList<(RepoMapProject Project, List<RepoMapFile> Files)> projects, string[] words, bool hasPath, int maxChars)
    {
        var ranked = projects.SelectMany(x => x.Files.Select(f => (x.Project, File: f, Score: Score(f, words)))).ToList();
        var title = $"Repo map: {projects.Count} project(s), {ranked.Count} file(s), {ranked.Sum(x => x.File.Types.Count)} type(s)";
        if (words.Length > 0)
        {
            title += $"; focus: {string.Join(", ", words)}";
            if (title.Length > maxChars / 4) title = title[..(maxChars / 4)] + "...";
            // Files that do not match say nothing about the focus; here they would only push the counts of the matching ones out.
            var matching = ranked.Where(x => x.Score > 0).ToList();
            if (matching.Count > 0) return RenderFiles(projects, matching, $"{title} ({matching.Count} matching file(s))", maxChars);
            title += " (matches nothing)";
        }
        if (!hasPath) return RenderOverview(projects, title, maxChars);
        // Nothing to rank by except size: let the projects take turns, or the first one would use up the budget.
        var turns = ranked.GroupBy(x => x.Project, (IEqualityComparer<RepoMapProject>)ReferenceEqualityComparer.Instance)
            .SelectMany(g => g.OrderByDescending(x => x.File.Types.Count).ThenBy(x => x.File.Path, StringComparer.Ordinal).Select((x, turn) => x with { Score = -turn })).ToList();
        return RenderFiles(projects, turns, title, maxChars);
    }

    /// <summary>One line per project. When even that is too long, first the references go, then the smallest projects.</summary>
    private static string RenderOverview(IReadOnlyList<(RepoMapProject Project, List<RepoMapFile> Files)> projects, string title, int maxChars)
    {
        // Mostly every project has the same target framework: say it once.
        var common = projects.GroupBy(x => x.Project.TargetFramework).MaxBy(g => g.Count())!.Key;
        const string how = "Overview only; to see files and types call again with 'path' (a directory or .csproj) or 'focus' (keywords).";
        var head = $"{title}\n{how}\nTarget framework {common} unless noted:\n";
        var room = maxChars - head.Length - 100;   // the omission note

        string Line((RepoMapProject Project, List<RepoMapFile> Files) x, int references) =>
            $"{(x.Project.Path.EndsWith("/" + x.Project.Name + ".csproj", StringComparison.Ordinal) ? "" : x.Project.Name + " ")}{x.Project.Path}"
            + (x.Project.TargetFramework == common ? "" : " " + x.Project.TargetFramework)
            + $" {x.Files.Count} files, {x.Files.Sum(f => f.Types.Count)} types{References(x.Project, references)}";

        var lines = projects.Select(x => Line(x, MaxReferencesShown)).ToList();
        if (lines.Sum(l => l.Length + 1) > room) lines = projects.Select(x => Line(x, 0)).ToList();
        var keep = new HashSet<int>();
        foreach (var i in Enumerable.Range(0, lines.Count).OrderByDescending(i => projects[i].Files.Sum(f => f.Types.Count)))
        {
            if (lines[i].Length + 1 > room) break;
            keep.Add(i);
            room -= lines[i].Length + 1;
        }
        var omitted = projects.Count - keep.Count;
        return Fit(head + string.Join('\n', lines.Where((_, i) => keep.Contains(i)))
            + (omitted > 0 ? $"\n[{omitted} smaller project(s) omitted; narrow with 'path' or raise max_chars]" : ""), maxChars);
    }

    /// <summary>The best files grouped by project, best project first. Projects without a shown file are only named in the last line.</summary>
    private static string RenderFiles(IReadOnlyList<(RepoMapProject Project, List<RepoMapFile> Files)> projects,
        IReadOnlyList<(RepoMapProject Project, RepoMapFile File, int Score)> files, string title, int maxChars)
    {
        var note = Math.Min(400, maxChars / 3);
        var budget = maxChars - title.Length - 1 - note;
        var headerBudget = budget / HeaderShare;
        var detailBudget = budget / 2;   // half for details of the best files, so they cannot hide how many others there are
        var headers = new Dictionary<RepoMapProject, string>(ReferenceEqualityComparer.Instance);
        var shown = new List<(RepoMapProject Project, string Block)>();
        foreach (var (project, file, _) in files.OrderByDescending(x => x.Score).ThenByDescending(x => x.File.Types.Count).ThenBy(x => x.File.Path, StringComparer.Ordinal))
        {
            if (budget < MinBlockLength + 1) break;
            var header = "";
            if (!headers.ContainsKey(project))
            {
                header = $"# {project.Name} ({project.Path}) {project.TargetFramework}{References(project, MaxReferencesShown)}";
                if (header.Length + 1 > headerBudget) header = "# " + project.Name;   // the file paths below still tell where it is
            }
            var cost = header.Length == 0 ? 0 : header.Length + 1;
            if (cost + CompactLength(file) + 1 > budget) continue;
            var block = detailBudget > 0 ? FileBlock(file, withMembers: true) : null;
            if (block is not null && block.Length + 1 <= detailBudget && cost + block.Length + 1 <= budget) detailBudget -= block.Length + 1;
            else block = FileBlock(file, withMembers: false);
            if (header.Length > 0) { headers[project] = header; headerBudget -= header.Length + 1; }
            shown.Add((project, block));
            budget -= cost + block.Length + 1;
        }

        var sb = new StringBuilder(title);
        foreach (var group in shown.GroupBy(x => x.Project, (IEqualityComparer<RepoMapProject>)ReferenceEqualityComparer.Instance))
        {
            sb.Append('\n').Append(headers[group.Key]);
            foreach (var (_, block) in group) sb.Append('\n').Append(block);
        }
        if (files.Count > shown.Count) sb.Append($"\n[{files.Count - shown.Count} more file(s) omitted; narrow with 'path' or 'focus', or raise max_chars]");
        var others = projects.Where(x => !headers.ContainsKey(x.Project)).Select(x => x.Project.Name).ToList();
        if (others.Count > 0)
        {
            var line = $"[{others.Count} project(s) without a shown file: ";
            var names = 0;
            for (var used = line.Length + 140; names < others.Count && used + others[names].Length + 2 <= note; names++) used += others[names].Length + 2;
            sb.Append('\n').Append(line).Append(string.Join(", ", others.Take(names))).Append(names < others.Count ? names == 0 ? "..." : ", ..." : "").Append(']');
        }
        return Fit(sb.ToString(), maxChars);
    }

    private static string References(RepoMapProject p, int max) => p.References.Count == 0 || max == 0 ? ""
        : $" -> {string.Join(", ", p.References.Take(max))}{(p.References.Count > max ? $", +{p.References.Count - max}" : "")}";

    private static string ProjectHeader(RepoMapProject p) =>
        $"# {p.Name} ({p.Path}) {p.TargetFramework}{References(p, int.MaxValue)}";

    /// <summary>Shortest possible file block: the two spaces of indent.</summary>
    private const int MinBlockLength = 2;

    /// <summary>Length of <c>FileBlock(f, withMembers: false)</c> without building it.</summary>
    private static int CompactLength(RepoMapFile f)
    {
        var n = 2 + f.Path.Length;
        foreach (var t in f.Types) n += 5 + t.Signature.Length;
        return n;
    }

    private static string FileBlock(RepoMapFile f, bool withMembers)
    {
        var sb = new StringBuilder("  " + f.Path);
        foreach (var t in f.Types)
        {
            sb.Append("\n    ").Append(t.Signature);
            if (!withMembers || t.Members.Count == 0) continue;
            var shown = t.Members.Take(MaxMembersShown).ToList();
            foreach (var m in shown) sb.Append("\n      ").Append(m);
            var more = t.Members.Count - shown.Count + t.MoreMembers;
            if (more > 0) sb.Append($"\n      ... +{more} more");
        }
        return sb.ToString();
    }

    /// <summary>Focus words: type name 5, file path 3, member 1 per word; without focus larger files (more types) simply sort first.</summary>
    internal static int Score(RepoMapFile f, IReadOnlyList<string> words)
    {
        if (words.Count == 0) return 0;
        var score = 0;
        var path = f.Path.ToLowerInvariant();
        foreach (var w in words)
        {
            if (path.Contains(w)) score += 3;
            foreach (var t in f.Types)
            {
                if (t.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) score += 5;
                score += t.Members.Count(m => m.Contains(w, StringComparison.OrdinalIgnoreCase));
            }
        }
        return score;
    }

    private static bool SameFile(string a, string b) => a.Replace('\\', '/').Equals(b, StringComparison.OrdinalIgnoreCase);

    private static string NormalizePath(string? p) => (p ?? "").Trim().Replace('\\', '/').Trim('/');

    private static bool UnderPath(string file, string prefix)
    {
        var f = file.Replace('\\', '/');
        return f.Equals(prefix, StringComparison.OrdinalIgnoreCase) || f.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
            || (prefix.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && f.StartsWith(prefix[..^7] + "/", StringComparison.OrdinalIgnoreCase));
    }
}
