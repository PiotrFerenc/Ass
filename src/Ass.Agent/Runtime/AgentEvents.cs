using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

/// <summary>UI-agnostic events of one turn.</summary>
public abstract record AgentEvent;
public sealed record TextDelta(string Text) : AgentEvent;
public sealed record ToolCallStarted(string CallId, string ToolName, IReadOnlyDictionary<string, object?>? Arguments) : AgentEvent;
public sealed record ToolCallCompleted(string CallId, string ToolName, string? Result, bool IsError) : AgentEvent;
/// <summary>A sub-agent started by the running call <paramref name="ParentCallId"/> is calling one of its own tools (progress only: its result is not reported).</summary>
public sealed record SubAgentActivity(string ParentCallId, string ToolName, IReadOnlyDictionary<string, object?>? Arguments) : AgentEvent;
public sealed record TodoItemInfo(int Id, string Title, bool IsComplete);
public sealed record TodoUpdated(IReadOnlyList<TodoItemInfo> Items) : AgentEvent;
public sealed record ModeChanged(string Mode) : AgentEvent;
/// <summary>Lessons from earlier work were handed to the agent before it plans (plan mode only).</summary>
public sealed record LessonsRecalled(IReadOnlyList<string> Titles, IReadOnlyList<string>? Ids = null) : AgentEvent;
/// <summary>Old tool results were replaced by short markers to save context: at the start of a turn (<see cref="HistoryPruner"/>) or before a model call in the middle of one (<see cref="ContextGuard"/>).</summary>
public sealed record HistoryPruned(int Results, int Characters) : AgentEvent;
public sealed record ApprovalRequested(ToolApprovalRequest Request) : AgentEvent;
/// <param name="Comment">What the user typed when rejecting the call, null when nothing was said.</param>
public sealed record ApprovalResolved(string RequestId, string ToolName, ApprovalDecision Decision, string? Comment = null) : AgentEvent;
/// <summary>
/// End of a turn. <paramref name="InputTokens"/> and <paramref name="OutputTokens"/> are everything the turn spent, including the model calls of
/// sub-agents (<paramref name="SubAgentTokens"/> says how much of the total that was). <paramref name="LastInputTokens"/> is the input size of
/// the MAIN agent's last model call only: it is the current size of the conversation (context fill), which a sub-agent's own short
/// conversation says nothing about. <paramref name="CachedInputTokens"/> is the part of <paramref name="InputTokens"/> the endpoint reported as
/// read from its prompt cache (sub-agents included); <paramref name="ModelCalls"/> is the number of model calls that reported usage, so a
/// consumer can tell "nothing cached" from "nothing measured yet". Only sub-agent runs started in this turn are counted; usage of a run
/// that reports after its turn was closed never appears in a later turn (see <see cref="Tools.SubAgentUsage"/>).
/// </summary>
public sealed record TurnCompleted(bool Cancelled, long? InputTokens, long? OutputTokens, long? LastInputTokens = null, long? SubAgentTokens = null,
    long? CachedInputTokens = null, int ModelCalls = 0) : AgentEvent;

/// <summary>Reads counters from <see cref="UsageDetails"/> that not every adapter version reports in the same place.</summary>
public static class TokenUsage
{
    /// <summary>
    /// Input tokens served from the endpoint's prompt cache, 0 when not reported. The typed property is what the OpenAI adapter referenced
    /// here fills (from <c>usage.prompt_tokens_details.cached_tokens</c>); older adapters and some other clients put the same number into
    /// <see cref="UsageDetails.AdditionalCounts"/> under a key such as "InputTokenDetails.CachedTokenCount", which is accepted as a fallback.
    /// </summary>
    public static long CachedInput(UsageDetails? usage)
    {
        if (usage is null) return 0;
        if (usage.CachedInputTokenCount is { } typed) return Math.Max(0, typed);
        if (usage.AdditionalCounts is not { } extra) return 0;
        foreach (var (key, value) in extra)
            if (key.EndsWith("CachedTokenCount", StringComparison.OrdinalIgnoreCase) || key.Equals("CachedInputTokenCount", StringComparison.OrdinalIgnoreCase))
                return Math.Max(0, value);
        return 0;
    }
}
/// <summary>Execute mode: the model tried to finish with unverified workspace edits; the runner asked it to build/test first (once per turn).</summary>
public sealed record VerificationRequested(IReadOnlyList<string> ChangedBy) : AgentEvent;
public sealed record TurnError(Error Error) : AgentEvent;

public sealed record ToolApprovalRequest(string RequestId, string ToolName, IReadOnlyDictionary<string, object?>? Arguments, string? DiffText);

public enum ApprovalDecision
{
    Reject,
    Approve,
    /// <summary>Approve and add a standing rule for this tool name for the rest of the session.</summary>
    AlwaysApproveTool,
    /// <summary>Approve and add a standing rule for this tool name with exactly these arguments.</summary>
    AlwaysApproveToolWithArguments,
}

/// <summary>A decision and, for a rejection, what the user wants instead (one line in their own words, for the model).</summary>
public sealed record ApprovalAnswer(ApprovalDecision Decision, string? Comment = null);

/// <summary>UI abstraction asked once per approval request (FR-A2/A3).</summary>
public interface IApprovalHandler
{
    ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct);

    /// <summary>What the runner calls. Only a handler with a person behind it can add a comment; the others just decide.</summary>
    async ValueTask<ApprovalAnswer> AnswerAsync(ToolApprovalRequest request, CancellationToken ct) => new(await DecideAsync(request, ct).ConfigureAwait(false));
}

/// <summary>Optional: computes the text to show in approval prompts (filled in by the tool layer); <see cref="Tools.ApprovalPreview"/> tells which of them are diffs.</summary>
public interface IApprovalPreviewProvider
{
    Task<string?> GetDiffAsync(string toolName, IReadOnlyDictionary<string, object?>? arguments, CancellationToken ct);
}

/// <summary>Turn lifecycle hooks, e.g. reset the Roslyn workspace (AR-3: new workspace per call/turn).</summary>
public interface IAgentTurnHooks
{
    ValueTask BeginTurnAsync(CancellationToken ct);
    ValueTask EndTurnAsync(CancellationToken ct);
}
