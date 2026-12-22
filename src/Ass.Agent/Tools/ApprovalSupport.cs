using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Features.Files;
using Ass.Application.Features.Git;
using Ass.Application.Models;
using Mediator;

namespace Ass.Agent.Tools;

/// <summary>
/// Cache of refactoring and project-edit diffs by preview id, shown in the approval prompt of the apply tools (the Application layer
/// has no "get preview" query). It is NOT cleared at a turn boundary: "the agent shows a preview, the user answers 'apply it'" spans
/// two turns. Like the stores that hold the changes themselves it is bounded (newest <see cref="Capacity"/>) and entries expire
/// after <see cref="DefaultTtl"/>; whether a preview may still be written is decided by the apply step, which compares the files
/// with their state at preview time (FR-R5).
/// </summary>
public sealed class PreviewCache(TimeProvider? clock = null, TimeSpan? ttl = null)
{
    public const int Capacity = 32;
    /// <summary>Same lifetime as the refactoring preview store, so a diff is never gone while its preview can still be applied.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _ttl = ttl ?? DefaultTtl;
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Diff, DateTimeOffset At)> _items = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public void Store(string previewId, string diffText)
    {
        lock (_gate)
        {
            if (!_items.ContainsKey(previewId)) _order.Enqueue(previewId);
            _items[previewId] = (diffText, _clock.GetUtcNow());
            while (_order.Count > Capacity) _items.Remove(_order.Dequeue());
        }
    }

    public string? Get(string previewId)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(previewId, out var item)) return null;
            if (_clock.GetUtcNow() - item.At <= _ttl) return item.Diff;
            _items.Remove(previewId);   // its id stays in _order and is skipped when it reaches the front
            return null;
        }
    }

    public void Clear()
    {
        lock (_gate) { _items.Clear(); _order.Clear(); }
    }
}

/// <summary>Argument extraction from model-supplied tool arguments (values may be JsonElement or CLR primitives).</summary>
internal static class ToolArgs
{
    public static string? Str(IReadOnlyDictionary<string, object?>? a, string key) => a is not null && a.TryGetValue(key, out var v) ? v switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement e => e.ToString(),
        _ => v.ToString(),
    } : null;

    public static bool Bool(IReadOnlyDictionary<string, object?>? a, string key) => a is not null && a.TryGetValue(key, out var v) && v switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        string s => bool.TryParse(s, out var b) && b,
        _ => false,
    };
}

/// <summary>Shows the user what will happen before they approve (FR-A2): file diffs, stored refactoring diffs, git summary, shell command.</summary>
internal sealed class ToolApprovalPreviewProvider(IMediator mediator, PreviewCache cache) : IApprovalPreviewProvider
{
    public async Task<string?> GetDiffAsync(string toolName, IReadOnlyDictionary<string, object?>? arguments, CancellationToken ct)
    {
        try
        {
            switch (toolName)
            {
                case ToolNames.WriteFile:
                {
                    var path = ToolArgs.Str(arguments, "path"); var content = ToolArgs.Str(arguments, "content");
                    if (path is null || content is null) return null;
                    var r = await mediator.Send(new PreviewWriteFileQuery(path, content), ct).ConfigureAwait(false);
                    return r.IsSuccess ? ToolOutput.Bound(r.Value.UnifiedDiff) : ToolOutput.Error(r.Error!);
                }
                case ToolNames.EditFile:
                {
                    var path = ToolArgs.Str(arguments, "path"); var oldText = ToolArgs.Str(arguments, "old_text"); var newText = ToolArgs.Str(arguments, "new_text");
                    if (path is null || oldText is null || newText is null) return null;
                    var r = await mediator.Send(new PreviewEditFileQuery(path, oldText, newText, ToolArgs.Bool(arguments, "replace_all")), ct).ConfigureAwait(false);
                    return r.IsSuccess ? ToolOutput.Bound(r.Value.UnifiedDiff) : ToolOutput.Error(r.Error!);
                }
                case ToolNames.CopyPath:
                case ToolNames.MovePath:
                case ToolNames.DeletePath:
                case ToolNames.CreateDirectory:
                {
                    var source = ToolArgs.Str(arguments, toolName is ToolNames.DeletePath or ToolNames.CreateDirectory ? "path" : "source");
                    if (source is null) return null;
                    var kind = toolName switch { ToolNames.CopyPath => PathOperationKind.Copy, ToolNames.MovePath => PathOperationKind.Move,
                        ToolNames.CreateDirectory => PathOperationKind.CreateDirectory, _ => PathOperationKind.Delete };
                    var operation = new PathOperation(kind, source, ToolArgs.Str(arguments, "destination"), ToolArgs.Bool(arguments, "overwrite"), ToolArgs.Bool(arguments, "recursive"));
                    var r = await mediator.Send(new PreviewPathOperationQuery(operation), ct).ConfigureAwait(false);
                    return r.IsSuccess ? ToolOutput.PathPreview(r.Value) : ToolOutput.Error(r.Error!);
                }
                case ToolNames.ApplyRefactoring:
                case ToolNames.ApplySyntaxEdit:
                case ToolNames.ApplyProjectEdit:
                {
                    var id = ToolArgs.Str(arguments, "preview_id");
                    return id is null ? null : cache.Get(id) ?? "(no stored diff for this preview id; the preview is unknown or has expired)";
                }
                case ToolNames.GitCommit:
                    return await GitSummaryAsync(ToolArgs.Str(arguments, "message"), ct).ConfigureAwait(false);
                case ToolNames.GitCreateBranch:
                    return $"Create branch '{ToolArgs.Str(arguments, "name")}' and switch to it.";
                case ToolNames.GitWorktreeAdd:
                    return WorktreeAddText(ToolArgs.Str(arguments, "name"), Blank(ToolArgs.Str(arguments, "branch")), Blank(ToolArgs.Str(arguments, "base")));
                case ToolNames.GitWorktreeRemove:
                    return WorktreeRemoveText(ToolArgs.Str(arguments, "name"), ToolArgs.Bool(arguments, "discard_changes"));
                case ToolNames.RunShell:
                    return ToolArgs.Str(arguments, "command");
                default:
                    return null;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"(preview unavailable: {ex.Message})";
        }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>The location is not an argument, so the preview says where Ass puts worktrees instead of echoing a path the model chose.</summary>
    private static string WorktreeAddText(string? name, string? branch, string? start) =>
        $"Create git worktree '{name}' outside the workspace (in '<repository>.worktrees' beside the repository, or in Ass:WorktreesDirectory), " +
        (branch is not null ? $"checking out the existing branch '{branch}'." : $"on a NEW branch '{name}' starting at {start ?? "HEAD"}.") +
        "\nThe current working tree and branch are not changed.";

    private static string WorktreeRemoveText(string? name, bool discardChanges) => discardChanges
        ? $"Remove git worktree '{name}' and DISCARD ITS CHANGES: every uncommitted and untracked file in that worktree will be lost. " +
          "They cannot be restored (/undo does not cover other worktrees).\nThe branch and its commits are kept. This call is asked for every time; \"always allow\" does not remember it."
        : $"Remove git worktree '{name}' (its directory is deleted; the branch and its commits are kept).\nGit refuses when the worktree has uncommitted or untracked changes, so nothing is lost.";

    private async Task<string> GitSummaryAsync(string? message, CancellationToken ct)
    {
        // Three independent read-only git queries: run them together instead of one after another.
        var statusTask = mediator.Send(new GetGitStatusQuery(), ct).AsTask();
        var stagedTask = mediator.Send(new GetGitDiffQuery(null, true), ct).AsTask();
        var workingTask = mediator.Send(new GetGitDiffQuery(null, false), ct).AsTask();
        await Task.WhenAll(statusTask, stagedTask, workingTask).ConfigureAwait(false);
        var parts = new List<string> { $"Commit message: {message}" };
        var status = await statusTask.ConfigureAwait(false);
        if (status.IsSuccess) parts.Add(ToolOutput.Lines(status.Value.Entries.Select(e => $"{e.Status} {e.Path}"), "No changed files."));
        foreach (var diff in new[] { await stagedTask.ConfigureAwait(false), await workingTask.ConfigureAwait(false) })
            if (diff.IsSuccess && !string.IsNullOrWhiteSpace(diff.Value)) parts.Add(ToolOutput.Bound(diff.Value, 10_000));
        return string.Join("\n\n", parts);
    }
}

/// <summary>
/// Calls whose approval is never turned into a standing rule, whatever the user picks: a rule keyed by the exact arguments would still
/// approve the next identical call silently, and for these every single call destroys something that cannot be brought back.
/// </summary>
public static class OneTimeApproval
{
    /// <summary>
    /// True for git_worktree_remove that discards changes (uncommitted work in that worktree is deleted). Read defensively: anything
    /// but an absent or plainly false discard_changes counts, so an oddly typed value can never slip past as "harmless".
    /// </summary>
    public static bool IsRequired(string toolName, IReadOnlyDictionary<string, object?>? arguments)
    {
        if (toolName != ToolNames.GitWorktreeRemove || arguments is null || !arguments.TryGetValue("discard_changes", out var value)) return false;
        return value switch
        {
            null or false => false,
            JsonElement { ValueKind: JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined } => false,
            string s => NotFalse(s),
            JsonElement { ValueKind: JsonValueKind.String } e => NotFalse(e.GetString()),
            _ => true,
        };
    }

    private static bool NotFalse(string? text) => !bool.TryParse(text, out var value) || value;

    /// <summary>
    /// "Always allow" becomes a single approval for such a call, and a rule for the whole tool becomes one for the exact arguments
    /// (so a remembered plain removal never covers a later one that discards changes, and one approved deletion never covers another path). Every other decision is returned unchanged.
    /// </summary>
    public static ApprovalDecision Narrow(ApprovalDecision decision, string toolName, IReadOnlyDictionary<string, object?>? arguments)
    {
        if (decision is not (ApprovalDecision.AlwaysApproveTool or ApprovalDecision.AlwaysApproveToolWithArguments)) return decision;
        if (IsRequired(toolName, arguments)) return ApprovalDecision.Approve;
        return toolName is ToolNames.GitWorktreeRemove or ToolNames.DeletePath ? ApprovalDecision.AlwaysApproveToolWithArguments : decision;
    }
}

/// <summary>
/// Decides per call whether the user must be asked. <c>ApprovalRequiredAIFunction</c> is sealed and static (FunctionInvokingChatClient checks
/// the tool type, not the call), so run_shell is always wrapped and the runner consults this before prompting: Allow and Deny (which the
/// Application pipeline rejects with "command.denied") are resolved without a prompt.
/// </summary>
public interface IApprovalAutoResolver
{
    /// <summary>True when the pending approval request must be approved silently (no prompt).</summary>
    bool ShouldSkipPrompt(string toolName, IReadOnlyDictionary<string, object?>? arguments);

    /// <summary>Same, for plan mode: only the built-in read-only allow-list is auto-approved (user-added AllowedCommands may mutate the workspace).</summary>
    bool ShouldSkipPromptInPlanMode(string toolName, IReadOnlyDictionary<string, object?>? arguments);
}

internal sealed class ShellApprovalAutoResolver(ICommandPolicy policy) : IApprovalAutoResolver
{
    public bool ShouldSkipPrompt(string toolName, IReadOnlyDictionary<string, object?>? arguments)
    {
        if (toolName != ToolNames.RunShell) return false;
        var command = ToolArgs.Str(arguments, "command");
        if (string.IsNullOrWhiteSpace(command)) return false;
        return policy.Evaluate(command).Decision != CommandDecision.RequireApproval;
    }

    public bool ShouldSkipPromptInPlanMode(string toolName, IReadOnlyDictionary<string, object?>? arguments)
    {
        if (toolName != ToolNames.RunShell) return false;
        var command = ToolArgs.Str(arguments, "command");
        if (string.IsNullOrWhiteSpace(command)) return false;
        var decision = policy.Evaluate(command).Decision;
        if (decision == CommandDecision.Deny) return true; // rejected by the pipeline anyway
        if (decision != CommandDecision.Allow) return false;
        return policy is not IBuiltInCommandCheck builtIn || builtIn.IsAllowedByBuiltInList(command);
    }
}

/// <summary>
/// Plan mode is read-only: every tool call that would reach the user's approval prompt (write/edit, refactoring and project edits, git,
/// packages, EF, openspec_archive, shell commands needing approval, skill scripts) is rejected up front, except writing files that belong
/// to planning: the OpenSpec change under openspec/changes (not the archive) and saved plans/notes under .ass/plans.
/// Tools that never prompt (reads, previews, todos, file memory) are not affected.
/// </summary>
public interface IPlanModeGuard
{
    /// <summary>Null when the call may go on to the normal approval flow; otherwise the reason it is rejected (shown to the model).</summary>
    string? Reject(string toolName, IReadOnlyDictionary<string, object?>? arguments);
}

internal sealed class PlanModeGuard(IWorkspaceRoot root) : IPlanModeGuard
{
    private static readonly string[] AllowedPrefixes = ["openspec/changes/", ".ass/plans/"];

    public string? Reject(string toolName, IReadOnlyDictionary<string, object?>? arguments)
    {
        if (toolName is ToolNames.WriteFile or ToolNames.EditFile && IsPlanningFile(ToolArgs.Str(arguments, "path"))) return null;
        return $"Blocked: '{toolName}' changes the workspace and plan mode is read-only. In plan mode you may only write the OpenSpec change files under " +
               "openspec/changes/<id>/ (not archive/), a saved plan or notes under .ass/plans/, and file memory. Put this action in the plan instead; " +
               "after the user approves the plan, switch to execute mode (mode_set) and do it there.";
    }

    private bool IsPlanningFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var resolved = root.Resolve(path); // symlinks and '..' resolved, must stay inside the workspace
        if (resolved.IsFailure) return false;
        var rel = root.ToRelative(resolved.Value);
        if (rel.StartsWith("openspec/changes/archive/", StringComparison.OrdinalIgnoreCase)) return false;
        return AllowedPrefixes.Any(p => rel.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Resets turn state at turn start: ITurnContext.BeginTurn (checkpoint flag). Previews are deliberately NOT dropped here: a preview
/// shown in one turn is usually applied in the next one, after the user said yes. They leave by their size bound and age
/// (<see cref="PreviewCache"/>, <see cref="FormatPreviewStore"/>), and a preview whose files changed is refused by the apply step.
/// </summary>
internal sealed class BuiltInTurnHook(ITurnContext turn) : IAgentTurnHooks
{
    public ValueTask BeginTurnAsync(CancellationToken ct) { turn.BeginTurn(); return ValueTask.CompletedTask; }
    public ValueTask EndTurnAsync(CancellationToken ct) => ValueTask.CompletedTask;
}

internal sealed record TurnHookRegistration(Func<IServiceProvider, IAgentTurnHooks> Factory, bool BuiltIn);

/// <summary>Runs all registered hooks: Begin in registration order, End in reverse. A failing End never prevents the others.</summary>
internal sealed class CompositeAgentTurnHooks(IServiceProvider sp, IEnumerable<TurnHookRegistration> registrations) : IAgentTurnHooks
{
    private IReadOnlyList<IAgentTurnHooks>? _hooks;
    private IReadOnlyList<IAgentTurnHooks> Hooks => _hooks ??= registrations.OrderByDescending(r => r.BuiltIn).Select(r => r.Factory(sp)).ToList();

    public async ValueTask BeginTurnAsync(CancellationToken ct)
    {
        foreach (var h in Hooks) await h.BeginTurnAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask EndTurnAsync(CancellationToken ct)
    {
        foreach (var h in Hooks.Reverse())
        {
            try { await h.EndTurnAsync(ct).ConfigureAwait(false); } catch (Exception) when (!ct.IsCancellationRequested) { }
        }
    }
}
