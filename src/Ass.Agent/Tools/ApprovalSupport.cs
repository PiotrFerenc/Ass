using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Files;
using Ass.Application.Features.Git;
using Ass.Application.Models;
using Mediator;

namespace Ass.Agent.Tools;

/// <summary>Bounded cache of refactoring diffs by preview id (the Application layer has no "get preview" query). Cleared every turn.</summary>
public sealed class PreviewCache
{
    private const int Capacity = 32;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public void Store(string previewId, string diffText)
    {
        lock (_gate)
        {
            if (!_items.ContainsKey(previewId)) _order.Enqueue(previewId);
            _items[previewId] = diffText;
            while (_order.Count > Capacity) _items.Remove(_order.Dequeue());
        }
    }

    public string? Get(string previewId)
    {
        lock (_gate) return _items.GetValueOrDefault(previewId);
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
                case ToolNames.ApplyRefactoring:
                case ToolNames.ApplySyntaxEdit:
                case ToolNames.ApplyProjectEdit:
                {
                    var id = ToolArgs.Str(arguments, "preview_id");
                    return id is null ? null : cache.Get(id) ?? "(no stored preview for this id; it may belong to an earlier turn)";
                }
                case ToolNames.GitCommit:
                    return await GitSummaryAsync(ToolArgs.Str(arguments, "message"), ct).ConfigureAwait(false);
                case ToolNames.GitCreateBranch:
                    return $"Create branch '{ToolArgs.Str(arguments, "name")}' and switch to it.";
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

    private async Task<string> GitSummaryAsync(string? message, CancellationToken ct)
    {
        var parts = new List<string> { $"Commit message: {message}" };
        var status = await mediator.Send(new GetGitStatusQuery(), ct).ConfigureAwait(false);
        if (status.IsSuccess) parts.Add(ToolOutput.Lines(status.Value.Entries.Select(e => $"{e.Status} {e.Path}"), "No changed files."));
        foreach (var staged in new[] { true, false })
        {
            var diff = await mediator.Send(new GetGitDiffQuery(null, staged), ct).ConfigureAwait(false);
            if (diff.IsSuccess && !string.IsNullOrWhiteSpace(diff.Value)) parts.Add(ToolOutput.Bound(diff.Value, 10_000));
        }
        return string.Join("\n\n", parts);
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
}

/// <summary>Resets turn state at turn start: ITurnContext.BeginTurn (checkpoint flag) and the refactoring preview cache.</summary>
internal sealed class BuiltInTurnHook(ITurnContext turn, PreviewCache cache) : IAgentTurnHooks
{
    public ValueTask BeginTurnAsync(CancellationToken ct) { turn.BeginTurn(); cache.Clear(); return ValueTask.CompletedTask; }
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
