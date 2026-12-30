using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Features.Files;
using Ass.Application.Features.Git;
using Ass.Application.Features.NuGet;
using Ass.Application.Models;
using Mediator;
using Microsoft.Extensions.AI;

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

    /// <summary>Read with the options the function invocation uses, so both see the same entries.</summary>
    public static T[]? List<T>(IReadOnlyDictionary<string, object?>? arguments, string key)
    {
        if (arguments is null || !arguments.TryGetValue(key, out var value) || value is null) return null;
        if (value is T[] typed) return typed;
        try
        {
            var json = value as JsonElement? ?? JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions);
            return json.Deserialize<T[]>(AIJsonUtilities.DefaultOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return null; }
    }
}

/// <summary>
/// What kind of text <see cref="ToolApprovalRequest.DiffText"/> is. It is decided by the tool, never by looking at the text: a shell command
/// or a task description may contain anything, also something that looks like a diff.
/// </summary>
public static class ApprovalPreview
{
    /// <summary>The text contains unified diffs, possibly with other lines between them.</summary>
    public static bool HasDiff(string toolName) => toolName is ToolNames.WriteFile or ToolNames.EditFile or ToolNames.EditFiles or ToolNames.ApplyRefactoring
        or ToolNames.ApplySyntaxEdit or ToolNames.ApplyProjectEdit or ToolNames.ApplyDelegatedEdits or ToolNames.GitCommit;

    /// <summary>The text is what will be executed and must never be folded.</summary>
    public static bool IsCommand(string toolName) => toolName is ToolNames.RunShell or ToolNames.ShellStart;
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
                    // Diffs are never cut here: nothing may be approved unseen (the prompt folds long ones).
                    var path = ToolArgs.Str(arguments, "path"); var content = ToolArgs.Str(arguments, "content");
                    if (path is null || content is null) return null;
                    var r = await mediator.Send(new PreviewWriteFileQuery(path, content), ct).ConfigureAwait(false);
                    return r.IsSuccess ? r.Value.UnifiedDiff : ToolOutput.Error(r.Error!);
                }
                case ToolNames.EditFile:
                {
                    var path = ToolArgs.Str(arguments, "path"); var oldText = ToolArgs.Str(arguments, "old_text"); var newText = ToolArgs.Str(arguments, "new_text");
                    if (path is null || oldText is null || newText is null) return null;
                    var r = await mediator.Send(new PreviewEditFileQuery(path, oldText, newText, ToolArgs.Bool(arguments, "replace_all")), ct).ConfigureAwait(false);
                    return r.IsSuccess ? r.Value.UnifiedDiff : ToolOutput.Error(r.Error!);
                }
                case ToolNames.EditFiles:
                {
                    if (EditBatch.FromArguments(arguments) is not { } edits) return null;
                    var r = await mediator.Send(new PreviewEditFilesQuery(edits), ct).ConfigureAwait(false);
                    return r.IsSuccess ? ToolOutput.EditsPreview(r.Value) : ToolOutput.Error(r.Error!);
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
                case ToolNames.CopyPaths:
                case ToolNames.MovePaths:
                case ToolNames.DeletePaths:
                {
                    if (PathBatch.FromArguments(toolName, arguments) is not { } operations) return null;
                    var r = await mediator.Send(new PreviewPathBatchQuery(operations), ct).ConfigureAwait(false);
                    return r.IsSuccess ? ToolOutput.PathsPreview(r.Value) : ToolOutput.Error(r.Error!);
                }
                case ToolNames.ApplyRefactoring:
                {
                    if (ToolArgs.List<string?>(arguments, "preview_ids") is not { Length: > 0 } ids) return null;
                    return ids.Length == 1 ? Stored(ids[0]) : string.Join("\n\n", ids.Select(id => $"=== preview {id}\n{Stored(id)}"));
                }
                case ToolNames.ApplySyntaxEdit:
                case ToolNames.ApplyProjectEdit:
                {
                    var id = ToolArgs.Str(arguments, "preview_id");
                    return id is null ? null : Stored(id);
                }
                case ToolNames.NuGetAdd:
                {
                    if (ToolArgs.List<PackageItem?>(arguments, "packages") is not { } items) return null;
                    var command = new NuGetAddCommand(PackageItem.ToAdd(items));
                    return command.Validate() is { } invalid ? ToolOutput.Error(invalid) : string.Join("\n", command.Packages.Select(NuGetCommands.Add));
                }
                case ToolNames.DelegateEdits:
                    return ToolArgs.List<EditTaskItem?>(arguments, "tasks") is { Length: > 0 } tasks ? EditAgents.StartPreview(EditTaskItem.ToTasks(tasks)) : null;
                case ToolNames.ApplyDelegatedEdits:
                {
                    if (ToolArgs.List<string>(arguments, "change_ids") is not { } changes) return null;
                    var r = await mediator.Send(new PreviewDelegatedEditsQuery(changes), ct).ConfigureAwait(false);
                    return r.IsSuccess ? r.Value : ToolOutput.Error(r.Error!);   // uncut: nobody has seen this code yet
                }
                case ToolNames.GitCommit:
                    return await GitSummaryAsync(ToolArgs.Str(arguments, "message"), ct).ConfigureAwait(false);
                case ToolNames.GitCreateBranch:
                    return $"Create branch '{ToolArgs.Str(arguments, "name")}' and switch to it.";
                case ToolNames.RunShell:
                case ToolNames.ShellStart:
                {
                    // The title is cut, so a directory other than the root is part of the text: the same command does something else there.
                    var command = ToolArgs.Str(arguments, "command");
                    return command is not null && ToolArgs.Str(arguments, "working_directory") is { } dir && !string.IsNullOrWhiteSpace(dir)
                        ? $"In directory {dir.ReplaceLineEndings(" ")}:\n{command}" : command;
                }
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

    private string Stored(string? id) => (id is null ? null : cache.Get(id)) ?? "(no stored diff for this preview id; the preview is unknown or has expired)";

    private async Task<string> GitSummaryAsync(string? message, CancellationToken ct)
    {
        // Three independent read-only git queries: run them together instead of one after another.
        var statusTask = mediator.Send(new GetGitStatusQuery(), ct).AsTask();
        var stagedTask = mediator.Send(new GetGitDiffQuery(null, true), ct).AsTask();
        var workingTask = mediator.Send(new GetGitDiffQuery(null, false), ct).AsTask();
        await Task.WhenAll(statusTask, stagedTask, workingTask).ConfigureAwait(false);
        var parts = new List<string> { $"Commit message: {IndentRest(message)}" };
        var status = await statusTask.ConfigureAwait(false);
        if (status.IsSuccess) parts.Add(ToolOutput.Lines(status.Value.Entries.Select(e => $"{e.Status} {e.Path}"), "No changed files."));
        foreach (var diff in new[] { await stagedTask.ConfigureAwait(false), await workingTask.ConfigureAwait(false) })
            if (diff.IsSuccess && !string.IsNullOrWhiteSpace(diff.Value)) parts.Add(ToolOutput.Bound(diff.Value, 10_000));
        return string.Join("\n\n", parts);
    }

    /// <summary>The further lines of the message are indented (as git log does), so that none of them can pass for a line of the diff below it.</summary>
    private static string? IndentRest(string? message) => message?.ReplaceLineEndings("\n").Replace("\n", "\n    ");
}

/// <summary>Tools whose approval never becomes a rule for the whole tool.</summary>
public static class StandingApproval
{
    /// <summary>A rule for deletions covers the exact arguments only, so one approved deletion never covers another path. Every other decision is returned unchanged.</summary>
    public static ApprovalDecision Narrow(ApprovalDecision decision, string toolName) =>
        decision == ApprovalDecision.AlwaysApproveTool && toolName is ToolNames.DeletePath or ToolNames.DeletePaths ? ApprovalDecision.AlwaysApproveToolWithArguments : decision;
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
/// packages, openspec_archive, shell commands needing approval, skill scripts) is rejected up front, except writing files that belong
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
        if (toolName == ToolNames.EditFiles && EditBatch.FromArguments(arguments) is { Count: > 0 } edits && edits.All(e => IsPlanningFile(e?.Path))) return null;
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
