using System.Globalization;
using System.Text.RegularExpressions;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Cli.Ui;

namespace Ass.Cli.Adapters;

/// <summary>
/// What one turn did, counted from the results of its tool calls, for the line that closes it. It states only what a tool reported:
/// files changed by shell commands are not counted, and neither are changes the user already had in the working tree.
/// </summary>
internal sealed partial class TurnTally(DateTimeOffset start)
{
    // Tools of the harness that keep the agent's own state; any other tool the catalog does not know (MCP, skill scripts) may write files.
    private static readonly HashSet<string> StateTools = new(StringComparer.Ordinal) { "todos_add", "todos_complete", "todos_remove", "mode_set", "load_skill", "read_skill_resource" };

    private readonly Dictionary<string, (IReadOnlyDictionary<string, object?>? Args, int Edits)> _open = [];
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _testRuns = [];   // since the last edit: what was run, and whether it passed
    private bool _uncounted;        // files changed, but the result does not say which or how many
    private bool _countable = true; // the +/- of every change is known and no file was changed twice
    private int _added, _removed;
    private int _edits;             // calls that changed something, or may have

    [GeneratedRegex(@"^(?:Edited |  )(?<path>.+) \(\+(?<a>\d+) -(?<r>\d+)\)", RegexOptions.CultureInvariant | RegexOptions.Multiline)] private static partial Regex EditCounts();

    public void Started(string callId, IReadOnlyDictionary<string, object?>? args) => _open[callId] = (args, _edits);

    /// <param name="passed">Null unless the call was a test run that says something about the tests.</param>
    public void Completed(string callId, string tool, string result, bool isError, bool? passed)
    {
        _open.Remove(callId, out var call);
        if (!isError) CountChanges(tool, call.Args, result);
        if (MayHaveWritten(tool, call.Args)) Edited();
        // A run that overlapped an edit may have tested the files from before it.
        if (passed is { } ok && call.Edits == _edits) RecordTests($"{tool}({ToolArguments.Summarize(call.Args, int.MaxValue / 4)})", ToolArguments.Summarize(call.Args).Length == 0, ok);
    }

    private void CountChanges(string tool, IReadOnlyDictionary<string, object?>? args, string result)
    {
        var paths = HistoryPruner.ChangedPaths(tool, args, result).Distinct(StringComparer.Ordinal).ToList();
        if (paths.Count == 0 && !(tool == ToolNames.NuGetAdd && result.Contains("Package added.", StringComparison.Ordinal))) return;
        Edited();

        // A moved file is one file, under its new name.
        if (tool is ToolNames.MovePath or ToolNames.MovePaths)
        {
            var sources = tool == ToolNames.MovePath ? [ToolArguments.GetString(args, "source")]
                : ToolArguments.Items(args, "items").Select(i => i.TryGetProperty("source", out var s) ? s.ToString() : null).ToList();
            foreach (var source in sources.OfType<string>().Select(Normalize)) { paths.Remove(source); _files.Remove(source); }
        }

        var directories = tool is ToolNames.CopyPath or ToolNames.MovePath or ToolNames.DeletePath && result.Contains("directory ", StringComparison.Ordinal)
            || tool is ToolNames.CopyPaths or ToolNames.MovePaths or ToolNames.DeletePaths && !result.Contains($"({paths.Count} file", StringComparison.Ordinal);
        if (directories || tool is ToolNames.NuGetAdd or ToolNames.ApplyFormatCode) { _uncounted = true; _countable = false; return; }

        var counts = tool is ToolNames.EditFile or ToolNames.EditFiles ? EditCounts().Matches(result) : null;
        if (counts is null || counts.Count != paths.Count || paths.Any(_files.Contains)) _countable = false;
        else foreach (Match m in counts)
        {
            _added += int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
            _removed += int.Parse(m.Groups["r"].Value, CultureInfo.InvariantCulture);
        }
        _files.UnionWith(paths);
    }

    private static string Normalize(string path)
    {
        path = path.Trim().Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return path;
    }

    /// <summary>Calls whose changes cannot be told from their result. Generous on purpose: it only takes a claim about tests back.</summary>
    private static bool MayHaveWritten(string tool, IReadOnlyDictionary<string, object?>? args) => tool switch
    {
        ToolNames.RunShell or ToolNames.ShellStart => ShellMutationClassifier.MayMutateSources(ToolArguments.GetString(args, "command")),
        ToolNames.GitCreateBranch or ToolNames.NuGetAdd => true,
        _ => !StateTools.Contains(tool) && !ToolNames.All.Contains(tool),
    };

    private void Edited()
    {
        _edits++;
        _testRuns.Clear();
    }

    /// <summary>A failed run counts until the same tests, or all tests, pass.</summary>
    private void RecordTests(string run, bool everything, bool passed)
    {
        if (everything && passed) _testRuns.Clear();
        _testRuns[run] = passed;
    }

    /// <summary>"4 files +82 -13 · tests OK · 1m20s", or null after a short turn that changed nothing.</summary>
    public string? Summary(DateTimeOffset now, string separator)
    {
        var elapsed = now - start;
        var changed = _files.Count > 0 || _uncounted;
        if (!changed && elapsed < TerminalNotifier.LongTurn) return null;
        var parts = new List<string>();
        if (changed)
        {
            var files = _files.Count == 0 ? "files changed" : $"{_files.Count}{(_uncounted ? "+" : "")} {(_files.Count == 1 && !_uncounted ? "file" : "files")}";
            parts.Add(_countable ? $"{files} +{_added} -{_removed}" : files);
        }
        if (_testRuns.Count > 0) parts.Add(_testRuns.Values.All(ok => ok) ? "tests OK" : "tests FAILED");
        parts.Add(StreamingRenderer.FormatDuration(elapsed));
        return string.Join($" {separator} ", parts);
    }
}
