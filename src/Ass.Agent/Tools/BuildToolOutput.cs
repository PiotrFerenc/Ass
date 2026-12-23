using System.Text;
using Ass.Application.Features.Build;

namespace Ass.Agent.Tools;

/// <summary>Renders build/test reports as compact model-friendly text (never the full raw output).</summary>
internal static class BuildToolOutput
{
    private const string Hint = "narrow with the project or filter parameter";
    private const int MaxMessageLines = 8, MaxStackFrames = 3;

    /// <summary>Keeps the assertion message and the first stack frames of a failure; the rest of a long trace is summarised.</summary>
    internal static string TrimFailureMessage(string message)
    {
        var lines = message.ReplaceLineEndings("\n").Split('\n');
        var kept = new List<string>();
        int msg = 0, frames = 0, dropped = 0;
        foreach (var line in lines)
        {
            var isFrame = line.TrimStart().StartsWith("at ", StringComparison.Ordinal);
            if (isFrame ? frames++ < MaxStackFrames : msg++ < MaxMessageLines) kept.Add(line);
            else dropped++;
        }
        if (dropped > 0) kept.Add($"[{dropped} more message/stack line(s) omitted]");
        return string.Join('\n', kept);
    }

    public static string Build(BuildReport r)
    {
        var d = r.Diagnostics;
        var sb = new StringBuilder();
        if (r.TimedOut) sb.AppendLine("Build timed out and was killed.");
        else if (r.Succeeded) sb.AppendLine(d.WarningCount == 0 ? "Build succeeded." : $"Build succeeded with {d.WarningCount} warning(s).");
        else sb.AppendLine($"Build FAILED (exit code {r.ExitCode}): {d.ErrorCount} error(s), {d.WarningCount} warning(s).");
        AppendDiagnostics(sb, d);
        AppendTail(sb, r.RawTail);
        return ToolOutput.Bound(sb.ToString().TrimEnd(), hint: Hint);
    }

    public static string Tests(TestReport r)
    {
        var t = r.Tests;
        var sb = new StringBuilder();
        if (r.TimedOut) sb.AppendLine("Test run timed out and was killed.");
        else if (r.BuildFailed) sb.AppendLine($"Build FAILED, tests did not run: {r.Build.ErrorCount} error(s), {r.Build.WarningCount} warning(s). Fix the build first.");
        else if (r.NothingMatched) sb.AppendLine("No test matches the filter; nothing was run.");
        else if (r.Succeeded) sb.AppendLine(t.SummaryFound ? $"All tests passed: passed {t.Passed}, failed 0, skipped {t.Skipped}, total {t.Total}." : "Tests succeeded (no summary line found).");
        else sb.AppendLine($"Tests FAILED (exit code {r.ExitCode}): failed {t.Failed}, passed {t.Passed}, skipped {t.Skipped}, total {t.Total}.");

        if (r.UnmatchedFilters.Count > 0) sb.AppendLine($"WARNING: no test matches {string.Join(", ", r.UnmatchedFilters.Select(f => $"'{f}'"))}; check the name.");
        if (r.BuildFailed) AppendDiagnostics(sb, r.Build);
        foreach (var f in t.Failures)
        {
            sb.Append("FAILED ").Append(f.Name);
            if (f.Path is not null) sb.Append("  at ").Append(f.Path).Append(f.Line is { } l ? ":" + l : "");
            sb.AppendLine();
            if (f.Message is not null) sb.AppendLine("  " + TrimFailureMessage(f.Message).Replace("\n", "\n  "));
        }
        if (t.OmittedFailures > 0) sb.AppendLine($"[{t.OmittedFailures} more failed test(s) omitted; run_tests with a filter on a test name to see them]");
        AppendTail(sb, r.RawTail);
        return ToolOutput.Bound(sb.ToString().TrimEnd(), hint: Hint);
    }

    private static void AppendDiagnostics(StringBuilder sb, MSBuildReport d)
    {
        // Errors first; identical code+message across locations collapse into one line with a count.
        foreach (var g in d.Diagnostics.OrderBy(x => x.Severity == BuildSeverity.Error ? 0 : 1)
                     .GroupBy(x => (x.Severity, x.Code, x.Message)))
        {
            var x = g.First();
            var n = g.Count();
            var loc = x.Path is null ? "" : x.Path + (x.Line is { } l ? $"({l},{x.Column ?? 1})" : "") + ": ";
            sb.Append(loc).Append(x.Severity == BuildSeverity.Error ? "error " : "warning ").Append(x.Code).Append(": ").Append(x.Message);
            if (n > 1) sb.Append($" (x{n}, also in: {string.Join(", ", g.Skip(1).Take(3).Select(y => y.Path is null ? "?" : y.Path + (y.Line is { } yl ? ":" + yl : "")))}{(n > 4 ? ", ..." : "")})");
            sb.AppendLine();
        }
        if (d.Omitted > 0) sb.AppendLine($"[{d.Omitted} more diagnostic(s) omitted; build a single project to see them]");
    }

    private static void AppendTail(StringBuilder sb, string? tail)
    {
        if (tail is null) return;
        sb.AppendLine("No diagnostics could be parsed; end of the raw output:");
        sb.AppendLine(tail);
    }
}
