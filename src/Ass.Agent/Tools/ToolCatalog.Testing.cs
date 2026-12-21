using System.ComponentModel;
using System.Text;
using Ass.Application.Features.Build;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Testing group: list_tests, run_affected_tests, preview_format_code / apply_format_code.</summary>
internal sealed partial class ToolCatalog
{
    private const int MaxListedTests = 300;
    private readonly FormatPreviewStore _formatPreviews = formatPreviews ?? new FormatPreviewStore();

    private IEnumerable<AIFunction> TestingTools() =>
    [
        Fn(ToolNames.ListTests, "Lists the tests of the workspace or of one test project via 'dotnet test --list-tests' (read-only, no approval), optionally only names containing 'filter' (case-insensitive). Capped at " + MaxListedTests + " names; the build diagnostics instead if the build fails.", ListTests),
        Fn(ToolNames.RunAffectedTests, "Runs only the tests affected by changes (read-only, no approval): maps changed files (explicit 'paths', or the git status when omitted) to their projects and runs the test projects that reference them, directly or transitively; narrow=true restricts each run to tests named after a changed type. Says so when nothing maps to a test project. Same result format as run_tests, per project.", RunAffectedTests),
        Fn(ToolNames.PreviewFormatCode, "Previews 'dotnet format' (respects .editorconfig) limited to the given C# files (read-only, no approval): returns the formatting issues per file and a preview_id when changes are needed. Nothing is written; apply with apply_format_code.", PreviewFormatCode),
        Fn(ToolNames.ApplyFormatCode, "Applies a format preview by preview_id: runs 'dotnet format' on exactly the previewed files and returns the files and the changed line counts. Requires user approval; fails with format.stale if the files changed since the preview.", ApplyFormatCode),
    ];

    private async Task<string> ListTests([Description("Optional test project/solution path relative to the workspace root (default: the workspace).")] string? project = null,
        [Description("Optional case-insensitive text the test name must contain (e.g. a class or method name).")] string? filter = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ListTestsQuery(Blank(project), Blank(filter)), ct), TestingToolOutput.ListTests);

    private async Task<string> RunAffectedTests([Description("Changed files relative to the workspace root. Default: files reported by git status.")] string[]? paths = null,
        [Description("Only run tests whose name contains a changed type name instead of the whole affected test projects.")] bool narrow = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new RunAffectedTestsQuery(paths is { Length: > 0 } ? paths : null, narrow), ct), TestingToolOutput.Affected);

    private async Task<string> PreviewFormatCode([Description("C# files to check, relative to the workspace root (max 50).")] string[] files,
        [Description("Optional .csproj/.sln path relative to the workspace root (needed when the workspace root holds several projects).")] string? project = null, CancellationToken ct = default)
    {
        var r = await mediator.Send(new PreviewFormatQuery(files ?? [], Blank(project)), ct).ConfigureAwait(false);
        if (r.IsSuccess) _formatPreviews.Store(r.Value);
        return Render(r, TestingToolOutput.RenderPreview);
    }

    private async Task<string> ApplyFormatCode([Description("Id returned by preview_format_code.")] string preview_id, CancellationToken ct = default)
    {
        var p = string.IsNullOrWhiteSpace(preview_id) ? null : _formatPreviews.Get(preview_id.Trim());
        if (p is null) return ToolOutput.Error(Error.Of("format.unknown_preview", "No format preview with this id (it may belong to an earlier turn). Call preview_format_code again."));
        return Render(await mediator.Send(new ApplyFormatCommand(p), ct), TestingToolOutput.RenderApplied);
    }
}

/// <summary>Renders Testing group results as compact model-friendly text.</summary>
internal static class TestingToolOutput
{
    public static string ListTests(ListTestsReport r)
    {
        var sb = new StringBuilder();
        if (r.TimedOut) return "Listing tests timed out and was killed.";
        if (!r.Succeeded)
        {
            sb.AppendLine($"Listing tests FAILED (exit code {r.ExitCode}): {r.Build.ErrorCount} build error(s).");
            foreach (var x in r.Build.Diagnostics.Where(d => d.Severity == BuildSeverity.Error))
                sb.AppendLine($"{x.Path}{(x.Line is { } l ? $"({l},{x.Column ?? 1})" : "")}: error {x.Code}: {x.Message}");
            if (r.RawTail is not null) sb.AppendLine("End of the raw output:").AppendLine(r.RawTail);
            return ToolOutput.Bound(sb.ToString().TrimEnd());
        }
        if (r.Total == 0) return "No tests found.";
        if (r.Tests.Count == 0) return $"No test name matches the filter ({r.Total} tests in total).";
        sb.AppendLine(r.Tests.Count == r.Total ? $"{r.Total} test(s):" : $"{r.Tests.Count} of {r.Total} test(s) match:");
        foreach (var t in r.Tests.Take(MaxLines)) sb.AppendLine(t);
        if (r.Tests.Count > MaxLines) sb.AppendLine($"[results truncated: {r.Tests.Count - MaxLines} more test(s) omitted; narrow with filter or project]");
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    private const int MaxLines = 300;

    public static string Affected(AffectedTestsReport r)
    {
        var sb = new StringBuilder();
        if (r.Runs.Count == 0)
        {
            sb.AppendLine("No tests were run: no changed file maps to a test project.");
            if (r.ChangedFiles.Count > 0) sb.AppendLine($"Changed files considered: {r.ChangedFiles.Count}.");
            foreach (var n in r.Notes) sb.AppendLine(n);
            sb.AppendLine("Use run_tests with an explicit project to run tests anyway.");
            return ToolOutput.Bound(sb.ToString().TrimEnd());
        }
        sb.AppendLine($"Affected test run: {r.Runs.Count} project(s) for {r.ChangedFiles.Count} changed file(s).");
        foreach (var run in r.Runs)
        {
            sb.AppendLine().AppendLine($"== {run.Project}{(run.Filter is null ? "" : "  [filter: " + run.Filter + "]")}");
            sb.AppendLine(BuildToolOutput.Tests(run.Report));
        }
        if (r.OmittedTargets > 0) sb.AppendLine().AppendLine($"[{r.OmittedTargets} more affected test project(s) not run: pass fewer paths]");
        foreach (var n in r.Notes) sb.AppendLine(n);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string RenderPreview(FormatPreview p)
    {
        var sb = new StringBuilder();
        if (p.TimedOut) return "dotnet format timed out and was killed.";
        if (!p.Succeeded)
        {
            sb.AppendLine($"dotnet format failed (exit code {p.ExitCode}).");
            if (p.RawTail is not null) sb.AppendLine(p.RawTail);
            return ToolOutput.Bound(sb.ToString().TrimEnd());
        }
        if (p.PreviewId is null) return $"No formatting changes needed in {p.Files.Count} file(s).";
        sb.AppendLine($"Preview id: {p.PreviewId}");
        sb.AppendLine($"dotnet format would change {p.Issues.Select(i => i.Path).Distinct().Count()} file(s); {p.IssueCount} issue(s):");
        foreach (var g in p.Issues.GroupBy(i => i.Path))
        {
            sb.AppendLine().AppendLine(g.Key);
            foreach (var i in g) sb.AppendLine($"  {i.Line}:{i.Column} {i.Code} {i.Message}");
        }
        if (p.Omitted > 0) sb.AppendLine($"[{p.Omitted} more issue(s) omitted]");
        sb.AppendLine().Append("Nothing has been written yet. To format, call apply_format_code with this preview id (the user must approve).");
        return ToolOutput.Bound(sb.ToString());
    }

    /// <summary>Start of the first line of an apply_format_code result; the formatted files follow, separated by ", " (read back by HistoryPruner).</summary>
    internal const string FormattedPrefix = "Formatted. Files: ";

    /// <summary>Short on purpose: the formatting diff is whitespace noise that would stay in the conversation; only its size is reported.</summary>
    public static string RenderApplied(FormatApplied a)
    {
        var files = FormattedPrefix + string.Join(", ", a.Files);
        if (!a.DiffAvailable) return files + "\n(no git diff available; the files may be untracked or unchanged)";
        var (added, removed) = ToolOutput.DiffStat(a.Diff);
        return $"{files}\nChanged lines: +{added} -{removed}. Line numbers may have shifted: read a file again before editing it (git_diff shows the details).";
    }
}
