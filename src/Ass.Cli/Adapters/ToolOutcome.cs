using Ass.Agent.Tools;

namespace Ass.Cli.Adapters;

/// <summary>
/// What a finished call means to the user. A build, test or shell tool that ran as it should reports success at tool level even when the
/// build, a test or the command failed: that is only in the first lines of its text (written by BuildToolOutput and ToolCatalog).
/// </summary>
/// <param name="Reason">First line of what went wrong; null for a successful call.</param>
/// <param name="Excerpt">The lines worth showing under the failed call; empty for tools other than build, test and shell.</param>
/// <param name="Hidden">Lines of the result that <paramref name="Excerpt"/> and <paramref name="Reason"/> leave out.</param>
internal sealed record ToolOutcome(bool Failed, string? Reason, IReadOnlyList<string> Excerpt, int Hidden)
{
    public const int ExcerptLines = 5;
    private static readonly ToolOutcome Success = new(false, null, [], 0);
    private static readonly string[] FailedRun = ["Build FAILED", "Build timed out", "Tests FAILED", "Test run timed out", "Listing tests FAILED", "Listing tests timed out"];

    public static bool IsTestRun(string tool) => tool is ToolNames.RunTests or ToolNames.RunAffectedTests;

    /// <param name="text">The result, already safe to print (see <see cref="Ui.TerminalText"/>).</param>
    public static ToolOutcome Of(string tool, string text, bool isError)
    {
        var error = isError || text.StartsWith("ERROR", StringComparison.Ordinal);
        var shell = tool == ToolNames.RunShell;
        var build = tool is ToolNames.BuildProject or ToolNames.ListTests || IsTestRun(tool);
        if (!shell && !build) return error ? new ToolOutcome(true, text, [], 0) : Success;

        var lines = text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        // An affected-tests result has one section per project; the first failed one explains the failure.
        var headline = error ? 0 : shell ? (lines.Count > 0 && ShellFailed(lines[0]) ? 0 : -1) : lines.FindIndex(IsFailedRun);
        if (headline < 0) return Success;
        if (lines.Count == 0) return new ToolOutcome(true, null, [], 0);

        var rest = lines[(headline + 1)..];
        // Reports list errors and failed tests first, so their start says most. Raw output (a shell command, or a report that could not
        // parse anything and ends with the raw tail) says it at the end.
        var raw = shell || rest.Any(l => l.StartsWith("No diagnostics could be parsed", StringComparison.Ordinal));
        var excerpt = raw ? rest.TakeLast(ExcerptLines).ToList() : rest.Take(ExcerptLines).ToList();
        return new ToolOutcome(true, lines[headline], excerpt, lines.Count - 1 - excerpt.Count);
    }

    /// <summary>True when a test tool reported that tests ran and all of them passed. An empty run ("no test matches") proves nothing.</summary>
    public static bool TestsPassed(string tool, string text, bool isError) =>
        IsTestRun(tool) && !isError && !text.StartsWith("ERROR", StringComparison.Ordinal) && text.Split('\n') is var lines && !lines.Any(IsFailedRun)
        && lines.Any(l => l.StartsWith("All tests passed", StringComparison.Ordinal) && !l.Contains("passed 0,", StringComparison.Ordinal) || l.StartsWith("Tests succeeded", StringComparison.Ordinal));

    private static bool IsFailedRun(string line) => FailedRun.Any(p => line.StartsWith(p, StringComparison.Ordinal));

    /// <summary>"exit code: N", possibly followed by a note such as "(timed out and killed)".</summary>
    private static bool ShellFailed(string line)
    {
        const string prefix = "exit code: ";
        return line.StartsWith(prefix, StringComparison.Ordinal) && (line[prefix.Length..].Split(' ')[0] != "0" || line.Contains("(timed out", StringComparison.Ordinal));
    }
}
