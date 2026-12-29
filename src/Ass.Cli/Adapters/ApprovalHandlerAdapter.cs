using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Cli.Ui;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Adapters;

/// <summary>Bridges the agent's <see cref="IApprovalHandler"/> to the TUI approval prompt (FR-A2/A3).</summary>
public sealed class ApprovalHandlerAdapter(IApprovalPresenter presenter, ConsoleGate gate) : IApprovalHandler
{
    public async ValueTask<AgentDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct) => (await AnswerAsync(request, ct).ConfigureAwait(false)).Decision;

    public async ValueTask<ApprovalAnswer> AnswerAsync(ToolApprovalRequest request, CancellationToken ct)
    {
        var narrow = IsNarrowRuleTool(request.ToolName);
        var label = narrow ? "Always allow this exact call (this session)"
            : $"Always allow {request.ToolName} (this session)";
        var ui = new ApprovalRequest(request.ToolName, ToolArguments.Summarize(request.Arguments, 120), request.DiffText, label, KindOf(request.ToolName));
        using var _ = await gate.EnterPromptAsync(ct).ConfigureAwait(false);
        var decision = await presenter.RequestApprovalAsync(ui, ct).ConfigureAwait(false);
        return new ApprovalAnswer(Map(decision.Choice, narrow), decision.Comment);
    }

    internal static PreviewKind KindOf(string toolName) =>
        ApprovalPreview.IsCommand(toolName) ? PreviewKind.Command : ApprovalPreview.HasDiff(toolName) ? PreviewKind.Diff : PreviewKind.Text;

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
        toolName is Ass.Agent.Tools.ToolNames.DeletePath or Ass.Agent.Tools.ToolNames.DeletePaths || toolName.Contains("shell", StringComparison.OrdinalIgnoreCase) || toolName.StartsWith("git", StringComparison.OrdinalIgnoreCase);
}
