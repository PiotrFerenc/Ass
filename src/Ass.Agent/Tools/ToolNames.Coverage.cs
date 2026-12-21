namespace Ass.Agent.Tools;

/// <summary>Coverage group: tool names. Part of <see cref="ToolNames"/>. None of them needs approval (same footing as run_tests).</summary>
public static partial class ToolNames
{
    public const string CoverageRun = "coverage_run", CoverageReport = "coverage_report", CoverageDiff = "coverage_diff";

    // A property (not a field) so the result does not depend on static initializer order across partial files.
    public static IReadOnlyList<string> CoverageAll => [CoverageRun, CoverageReport, CoverageDiff];
}
