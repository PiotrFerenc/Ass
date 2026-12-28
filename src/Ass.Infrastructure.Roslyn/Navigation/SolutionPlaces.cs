using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Roslyn.Navigation;

/// <summary>Where a source location is: workspace-relative file, its project (workspace-relative .csproj, or the name without a file) and what kind of code that is.</summary>
internal sealed record Place(string Path, string Project, bool Test, bool Generated);

/// <summary>Maps source locations of one solution snapshot to <see cref="Place"/>s, filters them by path and counts them. One instance per request.</summary>
internal sealed class SolutionPlaces(Solution solution, IWorkspaceRoot root)
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // Results cluster in files, and computing a relative path is the expensive part.
    private readonly Dictionary<SyntaxTree, Place> _places = [];

    public Place Of(Location location, ISymbol? symbol = null)
    {
        var tree = location.SourceTree!;
        if (_places.TryGetValue(tree, out var place)) { return place; }
        var document = solution.GetDocument(tree);
        var project = document?.Project ?? (symbol is null ? null : solution.GetProject(symbol.ContainingAssembly));
        var path = Mapping.RelativePath(tree.FilePath, root);
        // The output of a source generator is no document on disk, whatever its name.
        place = new Place(path, project is null ? "" : ProjectPath(project), TestCode.IsTest(path), document is null or SourceGeneratedDocument || GeneratedCode.IsGenerated(path));
        return _places[tree] = place;
    }

    private string ProjectPath(Project p) => p.FilePath is null ? p.Name : Mapping.RelativePath(p.FilePath, root);

    /// <summary>
    /// A predicate for "inside this directory, file or .csproj" (null = everything). Fails when the loaded solution has nothing there: an
    /// empty result would read as "no matches" although the path was wrong.
    /// </summary>
    public Result<Func<Place, bool>> Filter(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) { return Result<Func<Place, bool>>.Ok(_ => true); }
        var resolved = root.Resolve(path);
        if (resolved.IsFailure) { return Result<Func<Place, bool>>.Fail(resolved.Error!); }
        var wanted = Mapping.RelativePath(resolved.Value, root).TrimEnd('/');
        if (wanted is "." or "") { return Result<Func<Place, bool>>.Ok(_ => true); }

        if (wanted.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return solution.Projects.Any(p => ProjectPath(p).Equals(wanted, PathComparison))
                ? Result<Func<Place, bool>>.Ok(p => p.Project.Equals(wanted, PathComparison))
                : NothingThere(path);
        }
        bool Under(string file) => file.Equals(wanted, PathComparison) || file.StartsWith(wanted + "/", PathComparison);
        return solution.Projects.SelectMany(p => p.Documents).Any(d => d.FilePath is not null && Under(Mapping.RelativePath(d.FilePath, root)))
            ? Result<Func<Place, bool>>.Ok(p => Under(p.Path))
            : NothingThere(path);
    }

    private static Result<Func<Place, bool>> NothingThere(string path) =>
        Result<Func<Place, bool>>.Fail("symbol.path_not_in_workspace", $"'{path}' is no directory, file or project with C# code of the loaded solution.");

    /// <summary>Counts per project; inside a single project per directory, inside a single directory per file, so there is always something to narrow with.</summary>
    public static Distribution Distribute(IReadOnlyCollection<Place> places)
    {
        var projects = Count(places, p => p.Project.Length == 0 ? "(no project)" : p.Project);
        if (projects.Count > 1) { return new Distribution(projects, []); }
        var directories = Count(places, p => p.Path.LastIndexOf('/') is >= 0 and var slash ? p.Path[..slash] : ".");
        return new Distribution(projects, directories.Count > 1 ? directories : Count(places, p => p.Path));
    }

    private static List<PathCount> Count(IEnumerable<Place> places, Func<Place, string> key) =>
        places.GroupBy(key).Select(g => new PathCount(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Path, StringComparer.Ordinal).ToList();
}
