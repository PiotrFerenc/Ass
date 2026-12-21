using System.Text.RegularExpressions;

namespace Ass.Application.Features.Build;

public enum BuildSeverity { Error, Warning }

/// <summary>One MSBuild diagnostic. Path is workspace-relative (forward slashes) when it lies under the workspace; Line/Column are 1-based.</summary>
public sealed record BuildDiagnostic(BuildSeverity Severity, string Code, string Message, string? Path, int? Line, int? Column, string? Project);

/// <summary>Parsed MSBuild diagnostics: de-duplicated, errors first, capped. Counts cover all unique diagnostics, also the omitted ones.</summary>
public sealed record MSBuildReport(IReadOnlyList<BuildDiagnostic> Diagnostics, int ErrorCount, int WarningCount, int Omitted);

/// <summary>Pure parser for the console output of <c>dotnet build</c> (<c>path(line,col): error CSxxxx: message [project]</c>).</summary>
public static class MSBuildOutputParser
{
    public const int MaxDiagnostics = 50;
    private const int MaxMessageChars = 300;

    /// <summary>
    /// Only a guard against pathological input. Generous on purpose: a timed-out line is dropped, and on a starved machine (parallel
    /// test hosts in CI) one second was not always enough for the first match, which lost the only error line of a build.
    /// </summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(10);

    private static readonly Regex Line = new(
        @"^\s*(?:\d+>)?(?<file>.+?)(?:\((?<line>\d+)(?:,(?<col>\d+))?(?:,\d+,\d+)?\))?\s*:\s*(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex ProjectSuffix = new(@"\s\[(?<proj>[^\[\]]+\.(?:csproj|vbproj|fsproj|proj|sln|slnx|props|targets))\]\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    public static MSBuildReport Parse(string? output, string? workspaceRoot = null, int max = MaxDiagnostics) =>
        ParseLines(SplitLines(output), workspaceRoot, max);

    /// <summary>Splits console output into raw lines (a trailing '\r' is kept), so several parsers can share one split.</summary>
    internal static string[] SplitLines(string? output) => (output ?? string.Empty).Split('\n');

    /// <summary>Same as <see cref="Parse"/> for output that is already split by <see cref="SplitLines"/>.</summary>
    internal static MSBuildReport ParseLines(IReadOnlyList<string> lines, string? workspaceRoot = null, int max = MaxDiagnostics)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<BuildDiagnostic>();
        foreach (var raw in lines)
        {
            var text = raw.TrimEnd('\r');
            if (text.Length < 12 || text.Length > 4000) continue;
            // Cheap pre-filter: the pattern starts with a lazy group and would backtrack over every ordinary line.
            if (!text.Contains("error", StringComparison.OrdinalIgnoreCase) && !text.Contains("warning", StringComparison.OrdinalIgnoreCase)) continue;
            Match m;
            try { m = Line.Match(text); } catch (RegexMatchTimeoutException) { continue; }
            if (!m.Success) continue;

            var message = m.Groups["msg"].Value.Trim();
            string? project = null;
            var ps = ProjectSuffix.Match(message);
            if (ps.Success) { project = Relative(ps.Groups["proj"].Value, workspaceRoot); message = message[..ps.Index].TrimEnd(); }
            if (message.Length > MaxMessageChars) message = message[..MaxMessageChars] + "...";

            int? line = m.Groups["line"].Success ? int.Parse(m.Groups["line"].Value) : null;
            int? col = m.Groups["col"].Success ? int.Parse(m.Groups["col"].Value) : null;
            var file = m.Groups["file"].Value.Trim();
            string? path = line is null && file.IndexOfAny(['/', '\\', '.']) < 0 ? null : Relative(file, workspaceRoot);   // "MSBUILD : error MSB1009"
            var sev = m.Groups["sev"].Value.Equals("error", StringComparison.OrdinalIgnoreCase) ? BuildSeverity.Error : BuildSeverity.Warning;
            var d = new BuildDiagnostic(sev, m.Groups["code"].Value.ToUpperInvariant(), message, path, line, col, project);
            if (seen.Add($"{sev}|{d.Code}|{path}|{line}|{col}|{message}")) all.Add(d);
        }

        var errors = all.Count(d => d.Severity == BuildSeverity.Error);
        var ordered = all.Where(d => d.Severity == BuildSeverity.Error).Concat(all.Where(d => d.Severity == BuildSeverity.Warning)).ToList();
        var kept = ordered.Take(Math.Max(0, max)).ToList();
        return new MSBuildReport(kept, errors, all.Count - errors, ordered.Count - kept.Count);
    }

    /// <summary>Converts an absolute path under the workspace root to a root-relative path with forward slashes.</summary>
    public static string Relative(string path, string? root)
    {
        var p = path.Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(root)) return p;
        var r = root.Replace('\\', '/').TrimEnd('/');
        if (r.Length > 0 && p.StartsWith(r + "/", StringComparison.Ordinal)) return p[(r.Length + 1)..];
        return p;
    }
}
