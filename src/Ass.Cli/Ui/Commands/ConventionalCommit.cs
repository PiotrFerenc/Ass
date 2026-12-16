using System.Text.RegularExpressions;
using Ass.Application.Models;

namespace Ass.Cli.Ui.Commands;

/// <summary>
/// Proposes a Conventional Commits message (<c>type(scope): subject</c>) from the git status alone. It is a heuristic
/// (no model call): the type comes from what kind of files changed, the scope from the project folder, the subject from
/// the file names. The user can always accept, replace or cancel it.
/// </summary>
public static partial class ConventionalCommit
{
    public static readonly string[] Types = ["feat", "fix", "docs", "style", "refactor", "perf", "test", "build", "ci", "chore", "revert"];

    [GeneratedRegex(@"^(feat|fix|docs|style|refactor|perf|test|build|ci|chore|revert)(\([^)\r\n]+\))?!?: \S.*", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    public static bool IsConventional(string message) => Pattern().IsMatch(message.ReplaceLineEndings("\n").Split('\n')[0]);

    public static string Suggest(IReadOnlyList<GitStatusEntry> entries, string? branch)
    {
        var files = entries.Select(e => (Path: e.Path.Replace('\\', '/').Trim('"'), Status: e.Status.Trim())).ToList();
        if (files.Count == 0) return "chore: update";

        var type = TypeOf(files, branch);
        var scope = ScopeOf(files.Where(f => !IsDoc(f.Path) && !IsBuildFile(f.Path)).Select(f => f.Path).DefaultIfEmpty().ToList());
        var header = scope is null ? $"{type}: " : $"{type}({scope}): ";
        return header + Subject(files);
    }

    private static string TypeOf(List<(string Path, string Status)> files, string? branch)
    {
        if (files.All(f => IsTest(f.Path))) return "test";
        if (files.All(f => IsDoc(f.Path))) return "docs";
        if (files.All(f => f.Path.StartsWith(".github/", StringComparison.Ordinal))) return "ci";
        if (files.All(f => IsBuildFile(f.Path))) return "build";
        var source = files.Where(f => !IsTest(f.Path) && !IsDoc(f.Path) && !IsBuildFile(f.Path)).ToList();
        if (branch is not null && (branch.StartsWith("fix/", StringComparison.OrdinalIgnoreCase) || branch.StartsWith("hotfix/", StringComparison.OrdinalIgnoreCase)
                                   || branch.StartsWith("bugfix/", StringComparison.OrdinalIgnoreCase))) return "fix";
        if (source.Any(f => IsNew(f.Status) && f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))) return "feat";
        return "chore";
    }

    private static string? ScopeOf(List<string?> paths)
    {
        var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            if (p is null) return null;
            var parts = p.Split('/');
            if (parts.Length < 3 || parts[0] is not ("src" or "tests")) return null;   // outside a project folder: no single scope
            var name = parts[1];
            if (name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
            var last = name.Split('.')[^1];
            scopes.Add(last.ToLowerInvariant());
        }
        return scopes.Count == 1 ? scopes.First() : null;
    }

    private static string Subject(List<(string Path, string Status)> files)
    {
        var added = files.Where(f => IsNew(f.Status)).ToList();
        var removed = files.Where(f => f.Status.StartsWith('D')).ToList();
        var changed = files.Except(added).Except(removed).ToList();
        if (files.Count == 1)
        {
            var (path, _) = files[0];
            var verb = added.Count == 1 ? "add" : removed.Count == 1 ? "remove" : "update";
            return $"{verb} {System.IO.Path.GetFileName(path)}";
        }
        var parts = new List<string>();
        if (added.Count > 0) parts.Add($"add {Files(added.Count)}");
        if (changed.Count > 0) parts.Add($"update {Files(changed.Count)}");
        if (removed.Count > 0) parts.Add($"remove {Files(removed.Count)}");
        var subject = string.Join(", ", parts);
        return subject.Length > 60 ? subject[..60].TrimEnd() : subject;
    }

    private static string Files(int n) => n == 1 ? "1 file" : $"{n} files";
    private static bool IsNew(string status) => status.StartsWith('?') || status.StartsWith('A');
    private static bool IsTest(string p) => p.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) || p.Contains(".Tests/", StringComparison.OrdinalIgnoreCase)
                                            || p.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase);
    private static bool IsDoc(string p) => p.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                                           || p.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
    private static bool IsBuildFile(string p)
    {
        var name = System.IO.Path.GetFileName(p);
        return p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || name is ".gitignore" or "global.json" or "nuget.config" or ".editorconfig"
            || name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase);
    }
}
