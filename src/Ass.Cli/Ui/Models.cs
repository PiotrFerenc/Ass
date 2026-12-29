namespace Ass.Cli.Ui;

public enum AgentMode { Plan, Execute }

public enum TodoStatus { Pending, InProgress, Done }

public sealed record TodoItem(string Text, TodoStatus Status);

public enum ToolCallState { Started, Completed, Failed }

/// <summary>
/// UI-level description of a tool call status change. A tool the UI knows has a <paramref name="Target"/> and reads "Read src/a.cs";
/// any other one shows its arguments: "name(key=value)".
/// </summary>
public sealed record ToolCallStatus(string ToolName, string? ArgumentsSummary, ToolCallState State, TimeSpan? Duration = null, string? Error = null, string? Target = null);

public enum ApprovalChoice { Accept, Reject, AlwaysAllow }

/// <summary>How the preview of an approval request is shown.</summary>
public enum PreviewKind
{
    /// <summary>Unified diffs, possibly with other lines between them.</summary>
    Diff,
    /// <summary>Anything else, shown as it is.</summary>
    Text,
    /// <summary>A command: like <see cref="Text"/>, but never folded, so that nothing is run unseen.</summary>
    Command,
}

public sealed record ApprovalRequest(string ToolName, string ArgumentsSummary, string? Diff = null, string? AlwaysAllowLabel = null, PreviewKind Kind = PreviewKind.Diff);

/// <param name="Message">Why the prompt decided this way.</param>
/// <param name="Comment">What the user typed for the model when rejecting the call.</param>
public sealed record ApprovalDecision(ApprovalChoice Choice, string? Message = null, string? Comment = null)
{
    public bool IsApproved => Choice is ApprovalChoice.Accept or ApprovalChoice.AlwaysAllow;
}

public sealed record SessionSummary(string Id, string Title, DateTimeOffset LastUsed);

public sealed record UndoResult(bool Success, string Message);

public sealed record ModelChangeResult(bool Accepted, string? Warning = null);
