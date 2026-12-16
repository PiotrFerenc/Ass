using System.Text;
using Ass.Application.Features.Build;

namespace Ass.Agent.Tools;

/// <summary>Renders build/test reports as compact model-friendly text (never the full raw output).</summary>
internal static class BuildToolOutput
{
    public static string Build(BuildReport r)
    {
        var d = r.Diagnostics;
        var sb = new StringBuilder();
        if (r.TimedOut) sb.AppendLine("Build timed out and was killed.");
        else if (r.Succeeded) sb.AppendLine(d.WarningCount == 0 ? "Build succeeded." : $"Build succeeded with {d.WarningCount} warning(s).");
        else sb.AppendLine($"Build FAILED (exit code {r.ExitCode}): {d.ErrorCount} error(s), {d.WarningCount} warning(s).");
        AppendDiagnostics(sb, d);
        AppendTail(sb, r.RawTail);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Tests(TestReport r)
    {
        var t = r.Tests;
        var sb = new StringBuilder();
        if (r.TimedOut) sb.AppendLine("Test run timed out and was killed.");
        else if (r.BuildFailed) sb.AppendLine($"Build FAILED, tests did not run: {r.Build.ErrorCount} error(s), {r.Build.WarningCount} warning(s). Fix the build first.");
        else if (r.Succeeded) sb.AppendLine(t.SummaryFound ? $"All tests passed: passed {t.Passed}, failed 0, skipped {t.Skipped}, total {t.Total}." : "Tests succeeded (no summary line found).");
        else sb.AppendLine($"Tests FAILED (exit code {r.ExitCode}): failed {t.Failed}, passed {t.Passed}, skipped {t.Skipped}, total {t.Total}.");

        if (r.BuildFailed) AppendDiagnostics(sb, r.Build);
        foreach (var f in t.Failures)
        {
            sb.Append("FAILED ").Append(f.Name);
            if (f.Path is not null) sb.Append("  at ").Append(f.Path).Append(f.Line is { } l ? ":" + l : "");
            sb.AppendLine();
            if (f.Message is not null) sb.AppendLine("  " + f.Message.Replace("\n", "\n  "));
        }
        if (t.OmittedFailures > 0) sb.AppendLine($"[{t.OmittedFailures} more failed test(s) omitted]");
        AppendTail(sb, r.RawTail);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    private static void AppendDiagnostics(StringBuilder sb, MSBuildReport d)
    {
        foreach (var x in d.Diagnostics)
        {
            var loc = x.Path is null ? "" : x.Path + (x.Line is { } l ? $"({l},{x.Column ?? 1})" : "") + ": ";
            sb.Append(loc).Append(x.Severity == BuildSeverity.Error ? "error " : "warning ").Append(x.Code).Append(": ").Append(x.Message);
            sb.AppendLine();
        }
        if (d.Omitted > 0) sb.AppendLine($"[{d.Omitted} more diagnostic(s) omitted]");
    }

    private static void AppendTail(StringBuilder sb, string? tail)
    {
        if (tail is null) return;
        sb.AppendLine("No diagnostics could be parsed; end of the raw output:");
        sb.AppendLine(tail);
    }
}
