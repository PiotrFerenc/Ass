using Ass.Agent.Tools;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

/// <summary>Limits of <see cref="HistoryPruner"/>. The defaults are deliberately generous: pruning is a relief valve, not a summariser.</summary>
public sealed record HistoryPruningOptions
{
    public static HistoryPruningOptions Default { get; } = new();
    public static HistoryPruningOptions Disabled { get; } = new() { Enabled = false };

    public bool Enabled { get; init; } = true;
    /// <summary>Nothing happens while all tool results in the history together are smaller than this.</summary>
    public int TriggerChars { get; init; } = 120_000;
    /// <summary>A pass rewrites the history only when it frees at least this much, so the prompt cache is invalidated rarely and in one go.</summary>
    public int MinBatchChars { get; init; } = 30_000;
    /// <summary>Results of this many most recent user turns are never touched.</summary>
    public int KeepRecentTurns { get; init; } = 2;
    /// <summary>A result with at least this many newer tool results after it counts as old.</summary>
    public int MaxAgeResults { get; init; } = 60;
    /// <summary>Smaller results are left alone (nothing to gain).</summary>
    public int MinResultChars { get; init; } = 500;
}

public sealed record HistoryPruneResult(int Results, int Characters)
{
    public static HistoryPruneResult Nothing { get; } = new(0, 0);
}

/// <summary>
/// Cheap context relief that is independent of summarising (/compact): every model call re-sends all earlier tool results, and many of
/// them are dead weight. A result is replaced by a one-line marker when it is SUPERSEDED (a file read of a file (for read_files: of files that all) that was changed
/// (edit_file(s), write_file, a *_path(s) tool or an apply_* tool) or read again later; an older result of a state query such as build_project that was repeated later with the same arguments) or OLD
/// (many tool results ago). Rules that keep this safe:
/// only the text of a tool result changes, so every call keeps its result (pairs stay intact, nothing is removed or reordered);
/// the most recent turns are never touched; and the history is rewritten in batches (see <see cref="HistoryPruningOptions.MinBatchChars"/>),
/// because every rewrite invalidates the provider's prompt cache from the first changed message on.
/// </summary>
public static class HistoryPruner
{
    internal const string MarkerPrefix = "[Result removed by the application to save context: ";

    /// <summary>State queries whose older answer is worthless once the same query was asked again.</summary>
    private static readonly HashSet<string> SnapshotTools = new(StringComparer.Ordinal)
    {
        ToolNames.BuildProject, ToolNames.RunTests, ToolNames.RunAffectedTests, ToolNames.GetDiagnostics, ToolNames.GitStatus, ToolNames.GitDiff,
    };

    private sealed record ResultRef(FunctionResultContent Content, int Message, int Order, FunctionCallContent? Call, string Text);

    /// <summary>Replaces prunable tool results in place. Returns what was replaced (nothing when the thresholds are not reached).</summary>
    public static HistoryPruneResult Prune(IList<ChatMessage> messages, HistoryPruningOptions? options = null)
    {
        var o = options ?? HistoryPruningOptions.Default;
        if (!o.Enabled || messages.Count == 0) return HistoryPruneResult.Nothing;

        var calls = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        var results = new List<ResultRef>();
        long total = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            foreach (var c in messages[i].Contents)
            {
                if (c is FunctionCallContent call) calls[call.CallId] = call;
                else if (c is FunctionResultContent res)
                {
                    var text = res.Result?.ToString() ?? "";
                    total += text.Length;
                    results.Add(new ResultRef(res, i, results.Count, calls.GetValueOrDefault(res.CallId), text));
                }
            }
        }
        if (total < o.TriggerChars) return HistoryPruneResult.Nothing;

        var protectedFrom = ProtectedFrom(messages, o.KeepRecentTurns);
        if (protectedFrom <= 0) return HistoryPruneResult.Nothing;

        // What happened later, looked up from the end: the last successful change per file, the last read / state query per call key.
        var lastChange = new Dictionary<string, int>(StringComparer.Ordinal);
        var lastSame = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            if (r.Call is null) continue;
            foreach (var changed in ChangedPaths(r)) lastChange[changed] = r.Order;
            if ((r.Call.Name is ToolNames.ReadFile or ToolNames.ReadFiles || SnapshotTools.Contains(r.Call.Name)) && r.Content.Exception is null) lastSame[AgentRunner.CallKey(r.Call)] = r.Order;
        }

        var plan = new List<(ResultRef Result, string Reason)>();
        long gain = 0;
        foreach (var r in results)
        {
            if (r.Message >= protectedFrom) break;
            if (r.Text.Length < o.MinResultChars || r.Text.StartsWith(MarkerPrefix, StringComparison.Ordinal)) continue;
            var reason = Reason(r, results.Count, lastChange, lastSame, o);
            if (reason is null) continue;
            plan.Add((r, reason));
            gain += r.Text.Length;
        }
        if (plan.Count == 0 || gain < o.MinBatchChars) return HistoryPruneResult.Nothing;

        long freed = 0;
        foreach (var (r, reason) in plan)
        {
            var marker = $"{MarkerPrefix}{reason}. Call {r.Call?.Name ?? "the tool"} again if you need it.]";
            r.Content.Result = marker;
            freed += r.Text.Length - marker.Length;
        }
        return new HistoryPruneResult(plan.Count, (int)Math.Min(int.MaxValue, freed));
    }

    private static string? Reason(ResultRef r, int resultCount, Dictionary<string, int> lastChange, Dictionary<string, int> lastSame, HistoryPruningOptions o)
    {
        if (r.Call is { } call)
        {
            if (call.Name is ToolNames.ReadFile or ToolNames.ReadFiles)
            {
                // A read_files result goes as a whole, so it stays as long as one of its files is still as it was read.
                var paths = call.Name == ToolNames.ReadFile ? new[] { Path(call.Arguments?.ToDictionary()) }.OfType<string>().ToList() : ReadBatch.Paths(call).Select(Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                if (paths.Count > 0 && paths.All(p => lastChange.TryGetValue(p, out var changedAt) && changedAt > r.Order))
                    return paths.Count == 1 ? $"'{paths[0]}' was changed after this read" : $"all {paths.Count} files were changed after this read";
                if (lastSame.TryGetValue(AgentRunner.CallKey(call), out var again) && again > r.Order) return "the same read was repeated later";
            }
            else if (SnapshotTools.Contains(call.Name) && lastSame.TryGetValue(AgentRunner.CallKey(call), out var newer) && newer > r.Order)
                return $"a newer {call.Name} result exists";
        }
        return resultCount - 1 - r.Order >= o.MaxAgeResults ? $"it is older than the last {o.MaxAgeResults} tool results" : null;
    }

    /// <summary>
    /// Index of the first message of the oldest protected turn (0 = everything is protected). A turn starts at a user message with text;
    /// neighbouring user messages (a note of the application in front of the request) belong together and the build reminder the runner
    /// sends in the middle of a turn does not start one.
    /// </summary>
    internal static int ProtectedFrom(IList<ChatMessage> messages, int keepRecentTurns)
    {
        if (keepRecentTurns <= 0) return messages.Count;
        var turns = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (!IsUserText(messages[i])) continue;
            while (i > 0 && IsUserText(messages[i - 1])) i--;
            if (++turns == keepRecentTurns) return i;
        }
        return 0;
    }

    private static bool IsUserText(ChatMessage m) =>
        m.Role == ChatRole.User && m.Contents.Any(c => c is TextContent { Text.Length: > 0 }) && !string.Equals(m.Text, AgentRunner.VerificationReminder, StringComparison.Ordinal);

    /// <summary>
    /// The files a successful writing call changed (empty for every other call). edit_file(s), write_file and the *_path(s) tools name the files in the call. The
    /// apply tools only carry preview ids, so their files are read from the result, which lists them after a fixed prefix
    /// (<see cref="ToolOutput.AppliedPrefix"/>, <see cref="TestingToolOutput.FormattedPrefix"/>). A failed or rejected call has another
    /// text and yields nothing. Writing tools whose result does not list the files (run_shell, nuget_add, openspec_archive) are not
    /// guessed at: a read they made stale is only pruned by age. The old name of a file renamed by a refactoring is not listed either.
    /// </summary>
    private static IEnumerable<string> ChangedPaths(ResultRef r) =>
        r.Content.Exception is not null || r.Call is not { } call ? [] : ChangedPaths(call.Name, call.Arguments?.ToDictionary(), r.Text);

    /// <summary>The same for a call known by its name, arguments and result text (the CLI counts the files a turn changed with it).</summary>
    public static IEnumerable<string> ChangedPaths(string toolName, IReadOnlyDictionary<string, object?>? arguments, string result)
    {
        switch (toolName)
        {
            case ToolNames.EditFile when result.StartsWith("Edited ", StringComparison.Ordinal):
            case ToolNames.WriteFile when result.StartsWith("Wrote ", StringComparison.Ordinal):
            case ToolNames.DeletePath when result.StartsWith("Deleted ", StringComparison.Ordinal):
                return Path(arguments) is { } path ? [path] : [];
            // Reads of files inside a moved or deleted directory are not matched; they are only pruned by age.
            case ToolNames.MovePath when result.StartsWith("Moved ", StringComparison.Ordinal):
                return new[] { Path(arguments, "source"), Path(arguments, "destination") }.OfType<string>();
            case ToolNames.CopyPath when result.StartsWith("Copied ", StringComparison.Ordinal):
                return Path(arguments, "destination") is { } copy ? [copy] : [];
            case ToolNames.EditFiles when result.StartsWith("Edited ", StringComparison.Ordinal):
                return EditBatch.Paths(arguments).Select(Normalize).OfType<string>();
            case ToolNames.DeletePaths when result.StartsWith("Deleted ", StringComparison.Ordinal):
            case ToolNames.MovePaths when result.StartsWith("Moved ", StringComparison.Ordinal):
            case ToolNames.CopyPaths when result.StartsWith("Copied ", StringComparison.Ordinal):
                return (PathBatch.FromArguments(toolName, arguments) ?? [])
                    .SelectMany(o => new[] { o.Kind == PathOperationKind.Copy ? null : Normalize(o.Source), Normalize(o.Destination) }).OfType<string>();
            case ToolNames.ApplyRefactoring or ToolNames.ApplySyntaxEdit or ToolNames.ApplyProjectEdit or ToolNames.ApplyDelegatedEdits:
                return ListedPaths(result, ToolOutput.AppliedPrefix);
            // apply_format_code lists the files dotnet format ran on. One of them may have needed no change; treating it as changed
            // only costs a repeated read, while missing a reformatted file would keep line numbers that are no longer true.
            case ToolNames.ApplyFormatCode:
                return ListedPaths(result, TestingToolOutput.FormattedPrefix);
            default:
                return [];
        }
    }

    /// <summary>The ", "-separated paths on the first line of <paramref name="text"/> after <paramref name="prefix"/>; nothing when the text starts differently.</summary>
    private static IEnumerable<string> ListedPaths(string text, string prefix)
    {
        if (!text.StartsWith(prefix, StringComparison.Ordinal)) yield break;
        var end = text.IndexOf('\n', prefix.Length);
        var list = end < 0 ? text[prefix.Length..] : text[prefix.Length..end];
        foreach (var item in list.Split(", ", StringSplitOptions.RemoveEmptyEntries))
            if (Normalize(item) is { } path) yield return path;
    }

    private static string? Path(IReadOnlyDictionary<string, object?>? arguments, string argument = "path") => Normalize(ToolArgs.Str(arguments, argument));

    /// <summary>One spelling per file, so the path of a read and the path of a later change compare equal ('\\' and a leading "./" are dropped).</summary>
    private static string? Normalize(string? path)
    {
        var text = path?.Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(text)) return null;
        while (text.StartsWith("./", StringComparison.Ordinal)) text = text[2..];
        return text;
    }
}
