using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Delegate group: every task gets a sub-agent created just for it (see <see cref="SubAgent"/>); delegate_tasks runs several side by side.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> DelegateTools() =>
    [
        Fn(ToolNames.Delegate, "Hands one self-contained task to a new short-lived read-only agent and returns its concise answer with file:line references, so your own context stays small. It starts from zero: it sees only what you pass here, not this conversation. " +
            "Use it for questions spanning many files ('how does feature Y work?') or for an independent review of changes; not for what a few tool calls of your own would answer, or when you need exact text.", Delegate),
        Fn(ToolNames.DelegateTasks, "delegate for several independent tasks, worked on in parallel. No task sees the answer of another. A failed task does not affect the others.", DelegateTasks),
    ];

    private async Task<string> Delegate([Description("The task or question. Be specific about what you want to know.")] string task,
        [Description("What the agent must know: goal, relevant paths, what is already ruled out.")] string? context = null,
        [Description("'research' (default: find and explain) or 'review' (look for defects in changes).")] string? profile = null,
        [Description("What the answer should contain.")] string? expected_output = null, CancellationToken ct = default) =>
        subAgent is null ? "ERROR [delegate.failed]: delegate is not available in this host."
            : await subAgent.RunAsync(new SubAgentTask(task, Blank(context), Blank(profile), Blank(expected_output)), ct).ConfigureAwait(false);

    private async Task<string> DelegateTasks([Description("At most 8 tasks; the fields are those of delegate.")] DelegateItem?[] tasks, CancellationToken ct = default) =>
        subAgent is null ? "ERROR [delegate.failed]: delegate is not available in this host."
            : await subAgent.RunManyAsync((tasks ?? []).Select(t => new SubAgentTask(t?.Task ?? "", Blank(t?.Context), Blank(t?.Profile), Blank(t?.ExpectedOutput))).ToList(), ct).ConfigureAwait(false);
}
