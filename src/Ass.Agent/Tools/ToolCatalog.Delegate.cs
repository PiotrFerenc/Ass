using System.ComponentModel;
using Ass.Application.Features.Git;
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
        Fn(ToolNames.DelegateEdits, "Hands self-contained coding tasks to new agents that edit, build and test on their own, in parallel, each in its own copy of the repository. Returns per task an answer, the changed files and a change_id; the workspace is unchanged until apply_delegated_edits. " +
            "Use it when you judge a piece of work separable: clear outcome, own files, more than a few edits. Requires user approval.", DelegateEdits),
        Fn(ToolNames.ApplyDelegatedEdits, "Merges changes of delegate_edits into the workspace, all or none; a conflict is reported and writes nothing. Requires user approval. Build and test afterwards.", ApplyDelegatedEdits),
    ];

    private async Task<string> DelegateEdits([Description("At most 8 tasks that do not depend on each other and touch different code. context: everything the agent must know, it does not see this conversation. instructions: its role. effort: 'short', 'normal' or 'long'. continue_change: change_id of unfinished work to go on from; the new change replaces it.")] EditTaskItem?[] tasks, CancellationToken ct = default) =>
        editAgents is null ? "ERROR [delegate.failed]: edit agents are not available in this host." : await editAgents.RunAsync(EditTaskItem.ToTasks(tasks), ct).ConfigureAwait(false);

    private async Task<string> ApplyDelegatedEdits([Description("Ids returned by delegate_edits.")] string[] change_ids, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplyDelegatedEditsCommand(change_ids), ct).ConfigureAwait(false), ToolOutput.Applied);

    private async Task<string> Delegate([Description("The task or question. Be specific about what you want to know.")] string task,
        [Description("What the agent must know: goal, relevant paths, what is already ruled out.")] string? context = null,
        [Description("'research' (default: find and explain) or 'review' (look for defects in changes).")] string? profile = null,
        [Description("What the answer should contain.")] string? expected_output = null,
        [Description("Own role for the agent, replaces the profile's instructions.")] string? instructions = null,
        [Description("Only these read-only tools, by name (default: those of the profile).")] string?[]? tools = null,
        [Description("Time and steps: 'short', 'normal' (default) or 'long'.")] string? effort = null, CancellationToken ct = default) =>
        subAgent is null ? "ERROR [delegate.failed]: delegate is not available in this host."
            : await subAgent.RunAsync(Order(new(task, context, profile, expected_output, instructions, tools, effort)), ct).ConfigureAwait(false);

    private async Task<string> DelegateTasks([Description("At most 8 tasks; the fields are those of delegate.")] DelegateItem?[] tasks, CancellationToken ct = default) =>
        subAgent is null ? "ERROR [delegate.failed]: delegate is not available in this host."
            : await subAgent.RunManyAsync((tasks ?? []).Select(Order).ToList(), ct).ConfigureAwait(false);

    private static SubAgentTask Order(DelegateItem? t) => new(t?.Task ?? "", Blank(t?.Context), Blank(t?.Profile), Blank(t?.ExpectedOutput), Blank(t?.Instructions),
        t?.Tools?.Select(n => n?.Trim() ?? "").Where(n => n.Length > 0).ToList(), Blank(t?.Effort));
}
