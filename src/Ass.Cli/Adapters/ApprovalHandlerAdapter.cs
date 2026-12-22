using Ass.Agent.Runtime;
using Ass.Cli.Ui;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Adapters;

/// <summary>Bridges the agent's <see cref="IApprovalHandler"/> to the TUI approval prompt (FR-A2/A3).</summary>
public sealed class ApprovalHandlerAdapter(IApprovalPresenter presenter, ConsoleGate gate) : IApprovalHandler
{
    public async ValueTask<AgentDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct)
    {
        var narrow = IsNarrowRuleTool(request.ToolName);
        // A call that destroys data is approved one at a time: the key stays, but it says what it will really do (the runner enforces it).
        var once = Ass.Agent.Tools.OneTimeApproval.IsRequired(request.ToolName, request.Arguments);
        var label = once ? "Allow this once (never remembered: it discards changes)"
            : narrow ? "Always allow this exact call (this session)"
            : $"Always allow {request.ToolName} (this session)";
        var ui = new ApprovalRequest(request.ToolName, ToolArguments.Summarize(request.Arguments, 120), request.DiffText, label);
        using var _ = await gate.EnterAsync(ct).ConfigureAwait(false);
        var decision = await presenter.RequestApprovalAsync(ui, ct).ConfigureAwait(false);
        return once && decision.Choice == ApprovalChoice.AlwaysAllow ? AgentDecision.Approve : Map(decision.Choice, narrow);
    }

    public static AgentDecision Map(ApprovalChoice choice, bool narrow) => choice switch
    {
        ApprovalChoice.Accept => AgentDecision.Approve,
        ApprovalChoice.AlwaysAllow => narrow ? AgentDecision.AlwaysApproveToolWithArguments : AgentDecision.AlwaysApproveTool,
        _ => AgentDecision.Reject,
    };

    /// <summary>
    /// Standing rules are matched by tool name (FR-A3 caveat). Tools whose power is in their arguments (shell, git, deletion) get an
    /// exact-arguments rule so one approval never blanket-allows arbitrary commands.
    /// </summary>
    public static bool IsNarrowRuleTool(string toolName) =>
        toolName == Ass.Agent.Tools.ToolNames.DeletePath || toolName.Contains("shell", StringComparison.OrdinalIgnoreCase) || toolName.StartsWith("git", StringComparison.OrdinalIgnoreCase);
}
