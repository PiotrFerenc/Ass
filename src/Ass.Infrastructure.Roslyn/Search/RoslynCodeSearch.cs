using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>Concept search: refreshes the syntax index, ranks, reads the code of the best hits from the disk and adds their usages when a solution is loaded.</summary>
internal sealed class RoslynCodeSearch : ICodeSearch
{
    private const int HitsWithSource = 3;
    private const int MaxSourceLines = 40;

    private readonly IWorkspaceRoot _root;
    private readonly ILogger<RoslynCodeSearch> _log;
    private readonly UsageLookup _usages;

    public RoslynCodeSearch(IWorkspaceFiles files, IWorkspaceRoot root, IWorkspaceService workspace, ILogger<RoslynCodeSearch> log)
    {
        _root = root;
        _log = log;
        Index = new CodeIndex(files, root);
        _usages = new UsageLookup(workspace, root, log);
    }

    internal CodeIndex Index { get; }

    /// <summary>Time for the call sites and implementations of all hits together.</summary>
    internal TimeSpan UsageBudget { get; set; } = TimeSpan.FromSeconds(2);

    public async Task<Result<CodeSearchResult>> SearchAsync(CodeSearchRequest request, CancellationToken ct)
    {
        var scope = Scope(request.Path);
        if (scope.IsFailure) return Result<CodeSearchResult>.Fail(scope.Error!);
        try
        {
            var files = await Index.RefreshAsync(ct).ConfigureAwait(false);
            var ranking = await Task.Run(() => Ranker.Rank(files, SearchQuery.Parse(request.Query, Index.Terms), f => InScope(f.Path, scope.Value),
                d => request.Kind is null || request.Kind == d.Kind || (request.Kind == CodeSearchKinds.Type && d.IsType), request.MaxResults, ct), ct).ConfigureAwait(false);

            var top = ranking.Hits.Take(HitsWithSource).ToList();
            var usages = top.Count == 0 ? [] : await _usages.FindAsync(top, UsageBudget, ct).ConfigureAwait(false);
            var hits = new List<CodeSearchHit>(ranking.Hits.Count);
            for (var i = 0; i < ranking.Hits.Count; i++)
            {
                var (file, d, _, fields) = ranking.Hits[i];
                var source = i < top.Count ? await ReadSourceAsync(file.Path, d, ct).ConfigureAwait(false) : null;
                hits.Add(new CodeSearchHit(file.Path, d.StartLine, d.EndLine, d.Kind, d.Name, d.Container, d.Signature, Reason(ranking.Concepts, fields), source, i < usages.Length ? usages[i] : null));
            }
            return Result<CodeSearchResult>.Ok(new CodeSearchResult(hits, ranking.Total, ranking.Full, ranking.Projects.Select(p => new CodeSearchProject(p.Project, p.Matches)).ToList(),
                ranking.Unknown, ranking.Outside, scope.Value.Length == 0 ? files.Count : files.Count(f => InScope(f.Path, scope.Value))));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.LogWarning("Code search failed: {Message}", ex.Message); return Mapping.FromException<CodeSearchResult>(ex); }
    }

    /// <summary>The workspace-relative directory or file to search in; "" is everything. A project file stands for its directory.</summary>
    private Result<string> Scope(string? path)
    {
        if (path is null) return "";
        var resolved = _root.Resolve(path);
        if (resolved.IsFailure) return resolved;
        if (!Path.Exists(resolved.Value)) return Result<string>.Fail("path.not_found", $"'{path}' does not exist.");
        var full = resolved.Value.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(resolved.Value)! : resolved.Value;
        var relative = _root.ToRelative(full).Replace('\\', '/').Trim('/');
        return relative == "." ? "" : relative;
    }

    private static bool InScope(string path, string scope) =>
        scope.Length == 0 || (path.StartsWith(scope, StringComparison.Ordinal) && (path.Length == scope.Length || path[scope.Length] == '/'));

    private async Task<CodeSearchSource?> ReadSourceAsync(string path, Declaration d, CancellationToken ct)
    {
        try
        {
            var wanted = Math.Min(d.EndLine - d.StartLine + 1, MaxSourceLines);
            var lines = new List<string>(wanted);
            var number = 0;
            await foreach (var line in File.ReadLinesAsync(Path.Combine(_root.RootPath, path), ct).ConfigureAwait(false))
            {
                if (++number < d.StartLine) continue;
                lines.Add(line);
                if (lines.Count == wanted) break;
            }
            return new CodeSearchSource(lines, d.StartLine + lines.Count <= d.EndLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // changed since the refresh: the location still helps
    }

    /// <summary>Each term under the strongest field it was found in, e.g. "name: retry; body: delay; missing: jitter".</summary>
    private static string Reason(IReadOnlyList<Concept> concepts, TermField[] fields) => string.Join("; ", concepts.Select((c, i) => (c.Display, Field: Strongest(fields[i])))
        .GroupBy(x => x.Field).OrderBy(g => g.Key.Order).Select(g => $"{g.Key.Label}: {string.Join(", ", g.Select(x => x.Display))}"));

    private static (int Order, string Label) Strongest(TermField f) =>
        (f & TermField.Name) != 0 ? (0, "name") : (f & TermField.Doc) != 0 ? (1, "comment") : (f & TermField.Signature) != 0 ? (2, "signature")
        : (f & TermField.Container) != 0 ? (3, "in type") : (f & TermField.Text) != 0 ? (4, "text") : (f & TermField.Body) != 0 ? (5, "body")
        : (f & TermField.Path) != 0 ? (6, "path") : (7, "missing");
}
