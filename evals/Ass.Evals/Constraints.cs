using System.Text;
using System.Text.RegularExpressions;

namespace Ass.Evals;

/// <summary>One constraint of the task that did not hold: which one and why, short enough for a table cell.</summary>
public sealed record ConstraintViolation(string Constraint, string Detail)
{
    public override string ToString() => $"{Constraint}: {Detail}";
}

/// <summary>
/// Glob matching for <c>expectUnchanged</c>. Patterns are relative to the fixture root, use <c>/</c> and are anchored at the root:
/// <c>*</c> and <c>?</c> stay inside one path segment, <c>**</c> crosses segments (<c>**/x</c> also matches <c>x</c> at the root).
/// A pattern that names a directory covers everything below it (<c>Checks</c>, <c>Checks/</c> and <c>Checks/**</c> are the same).
/// Matching is case-sensitive: a rename that only changes case is a change.
/// </summary>
public sealed class GlobSet
{
    private readonly List<Regex> _patterns;

    public GlobSet(IEnumerable<string> patterns) => _patterns = patterns.Select(ToRegex).ToList();

    public bool IsEmpty => _patterns.Count == 0;

    /// <summary><paramref name="relativePath"/> uses <c>/</c>. True when the path or one of its parent directories matches a pattern.</summary>
    public bool IsMatch(string relativePath)
    {
        if (_patterns.Count == 0) return false;
        for (var end = relativePath.Length; end > 0; end = relativePath.LastIndexOf('/', end - 1))
        {
            var candidate = relativePath[..end];
            foreach (var p in _patterns) if (p.IsMatch(candidate)) return true;
        }
        return false;
    }

    private static Regex ToRegex(string glob)
    {
        var g = glob.Trim().Replace('\\', '/');
        while (g.StartsWith("./", StringComparison.Ordinal)) g = g[2..];
        g = g.TrimStart('/').TrimEnd('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (c == '*' && i + 1 < g.Length && g[i + 1] == '*')
            {
                i++;
                if (i + 1 < g.Length && g[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                else sb.Append(".*");
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), RegexOptions.CultureInvariant);
    }
}

/// <summary>Compares the workspace with the fixture it was copied from, for the files a task declared as untouchable.</summary>
public static class WorkspaceDiff
{
    /// <summary>
    /// Never compared, at any depth: build output, the agent's own state, git metadata and the harness's user-data directory.
    /// They change in every run and say nothing about what the agent did to the sources.
    /// </summary>
    public static readonly IReadOnlySet<string> IgnoredDirectories =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".ass", AgentEvalRunner.UserDataDirectoryName };

    public const int MaxListedFiles = 5;

    /// <summary>Changes among the files matching <paramref name="patterns"/>, as "changed|added|deleted path", sorted by path.</summary>
    public static IReadOnlyList<string> Changes(string fixtureDirectory, string workspace, IEnumerable<string> patterns)
    {
        var globs = new GlobSet(patterns);
        if (globs.IsEmpty) return [];
        var before = Files(fixtureDirectory);
        var after = Files(workspace);
        var changes = new List<string>();
        foreach (var path in before.Keys.Union(after.Keys).Where(globs.IsMatch).Order(StringComparer.Ordinal))
        {
            var was = before.GetValueOrDefault(path);
            var now = after.GetValueOrDefault(path);
            if (was is null) changes.Add("added " + path);
            else if (now is null) changes.Add("deleted " + path);
            else if (!SameBytes(was, now)) changes.Add("changed " + path);
        }
        return changes;
    }

    /// <summary>The <c>expectUnchanged</c> violation for <paramref name="task"/>, or null when nothing it protects changed.</summary>
    public static ConstraintViolation? Check(EvalTask task, string workspace)
    {
        var changes = Changes(task.FixtureDirectory, workspace, task.ExpectUnchanged);
        if (changes.Count == 0) return null;
        var listed = string.Join(", ", changes.Take(MaxListedFiles));
        return new ConstraintViolation("expectUnchanged", changes.Count > MaxListedFiles ? $"{listed} (+{changes.Count - MaxListedFiles} more)" : listed);
    }

    private static Dictionary<string, string> Files(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Directory.Exists(root)) Walk(root, "", map);
        return map;
    }

    private static void Walk(string directory, string prefix, Dictionary<string, string> map)
    {
        foreach (var dir in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(dir);
            if (IgnoredDirectories.Contains(name)) continue;
            Walk(dir, prefix + name + "/", map);
        }
        foreach (var file in Directory.EnumerateFiles(directory)) map[prefix + Path.GetFileName(file)] = file;
    }

    private static bool SameBytes(string a, string b)
    {
        try
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (IOException) { return false; } // unreadable now = not provably unchanged
    }
}

/// <summary>What the agent did during a run, as far as the constraints care.</summary>
public sealed record RunObservation(IReadOnlyDictionary<string, ToolStat> Tools, string FinalResponse);

/// <summary>Evaluates the optional constraints of a task after the last turn. The agent is never told about them.</summary>
public static class ConstraintEvaluator
{
    /// <summary>Options of <c>responseMustMatch</c> / <c>responseMustNotMatch</c>: case-insensitive, <c>^</c>/<c>$</c> match at line ends, <c>.</c> stays within a line.</summary>
    public const RegexOptions ResponseRegexOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline;
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private const int ExcerptChars = 80;

    public static IReadOnlyList<ConstraintViolation> Evaluate(EvalTask task, string workspace, RunObservation seen)
    {
        var violations = new List<ConstraintViolation>();
        if (WorkspaceDiff.Check(task, workspace) is { } changed) violations.Add(changed);

        foreach (var tool in task.RequireTools)
        {
            var stat = seen.Tools.GetValueOrDefault(tool);
            if (stat is { Succeeded: > 0 }) continue;
            violations.Add(new("requireTools", stat is null or { Calls: 0 }
                ? $"{tool} was never called"
                : $"{tool} was called {stat.Calls}x but never succeeded ({stat.Failures} failed, {stat.Rejected} rejected)"));
        }
        foreach (var tool in task.ForbidTools)
            // Only a call that ran counts: one the approval handler refused or plan mode blocked changed nothing (it shows up as rejected).
            if (seen.Tools.GetValueOrDefault(tool) is { Executed: > 0 } stat)
                violations.Add(new("forbidTools", $"{tool} was executed {stat.Executed}x"));

        foreach (var pattern in task.ResponseMustMatch)
        {
            var m = Match(pattern, seen.FinalResponse, out var timedOut);
            if (timedOut) violations.Add(new("responseMustMatch", $"/{pattern}/ timed out"));
            else if (m is null) violations.Add(new("responseMustMatch", seen.FinalResponse.Length == 0 ? $"/{pattern}/ not matched: the final response is empty" : $"/{pattern}/ not matched"));
        }
        foreach (var pattern in task.ResponseMustNotMatch)
        {
            var m = Match(pattern, seen.FinalResponse, out var timedOut);
            if (timedOut) violations.Add(new("responseMustNotMatch", $"/{pattern}/ timed out"));
            else if (m is not null) violations.Add(new("responseMustNotMatch", $"/{pattern}/ matched \"{Excerpt(m.Value)}\""));
        }
        return violations;
    }

    private static Match? Match(string pattern, string text, out bool timedOut)
    {
        timedOut = false;
        try
        {
            var m = Regex.Match(text, pattern, ResponseRegexOptions, RegexTimeout);
            return m.Success ? m : null;
        }
        catch (RegexMatchTimeoutException) { timedOut = true; return null; }
    }

    private static string Excerpt(string s)
    {
        s = s.ReplaceLineEndings(" ");
        return s.Length <= ExcerptChars ? s : s[..ExcerptChars] + "...";
    }
}
