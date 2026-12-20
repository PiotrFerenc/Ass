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

/// <summary>Ranks files and renders the map as plain text that never exceeds the character budget.</summary>
public static class RepoMapRenderer
{
    public const int DefaultMaxChars = 6000, MinMaxChars = 500, HardMaxChars = 30_000;
    private const int MaxMembersShown = 25;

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
        var text = sb.ToString().TrimEnd();
        return text.Length <= maxChars ? text : text[..(maxChars - 40)] + "\n[map truncated to fit max_chars]";
    }

    private static string ProjectHeader(RepoMapProject p) =>
        $"# {p.Name} ({p.Path}) {p.TargetFramework}" + (p.References.Count > 0 ? $" -> {string.Join(", ", p.References)}" : "");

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
