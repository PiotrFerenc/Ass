using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tools;

/// <summary>
/// The sub-agents behind <c>delegate_edits</c>: each works in its own git worktree with its own services, so several can edit and build at
/// the same time without seeing each other. Inside the worktree nothing asks for approval; the user agrees to the start (the agent builds and
/// tests code nobody has seen) and to what reaches the workspace (<c>apply_delegated_edits</c>). The worktree is deleted when the agent is
/// done, whatever the outcome; what it changed is kept as a change id, also when it ran out of time, and another agent can go on from there.
/// </summary>
internal sealed class EditAgents(SubAgent agent, SubAgentHost host, IWorktreeService worktrees, IProjectMemory memory, IEditWorkspaceFactory? workspaces = null)
{
    /// <summary>Fewer than read-only agents: each loads the solution and runs builds of its own.</summary>
    internal const int MaxParallelRuns = 3;
    private const int MaxListedFiles = 50;
    private const string DefaultRole = "A careful developer who knows the conventions of this repository.";

    private const string Continued = "\n\nYour copy already contains the unfinished work of an earlier agent on this task, as uncommitted changes (`git_status`, `git_diff`). " +
        "Read it first and go on from there; do not start over.";

    private sealed record Outcome(string Text, bool Failed);

    public async Task<string> RunAsync(IReadOnlyList<SubAgentTask> tasks, CancellationToken ct)
    {
        if (tasks.Count == 0) return SubAgent.Fail("tasks must not be empty.");
        if (tasks.Count > SubAgent.MaxRunsPerTurn) return SubAgent.Fail($"{tasks.Count} tasks given; at most {SubAgent.MaxRunsPerTurn} are allowed per turn.");
        if (workspaces is null) return SubAgent.Fail("edit agents are not available in this host.");
        if (tasks.Where(t => t.ContinueChange is not null).GroupBy(t => t.ContinueChange).FirstOrDefault(g => g.Count() > 1) is { } twice)
            return SubAgent.Fail($"change '{twice.Key}' can be continued by one task only.");
        var client = host.Client is { } main ? new SharedRequestLimit().Wrap(main) : null;
        // The call all of them belong to; read here, because inside a sub-agent the current context is that of its own tool calls.
        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
        var conventions = await memory.LoadAsync(ct).ConfigureAwait(false);
        var outcomes = await Bounded.MapAsync(tasks, MaxParallelRuns, t => RunOneAsync(t, client, conventions, callId, ct), ct).ConfigureAwait(false);
        // An error alone must look like one: the runner, the renderer and the evals recognise a failed call by its first characters.
        var failed = outcomes.All(o => o.Failed) ? SubAgent.Fail("no task was completed.") + "\n" : "";
        return failed + string.Join("\n\n", outcomes.Select((o, i) => $"=== {i + 1}. {SubAgent.Title(tasks[i].Task)} ===\n{o.Text}"));
    }

    private async Task<Outcome> RunOneAsync(SubAgentTask task, IChatClient? shared, string? conventions, string? callId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.Task)) return new(SubAgent.Fail("task must not be empty."), true);
        var shaped = SubAgentProfile.Edit.WithEffort(task.Effort);
        if (shaped.IsFailure) return new(ToolOutput.Error(shaped.Error!), true);
        if (shared is null) return new(SubAgent.Fail("no chat client available."), true);
        var usage = host.Usage.Begin();
        if (usage.Number > SubAgent.MaxRunsPerTurn) return new(SubAgent.LimitReached, true);

        var profile = shaped.Value with
        {
            Instructions = Prompt.SystemPromptBuilder.EditAgent(task.Instructions ?? DefaultRole, conventions, shaped.Value.MaxAnswerChars),
            MaxOutputTokens = Math.Min(shaped.Value.MaxOutputTokens, host.MaxOutputTokens ?? int.MaxValue),
        };
        var created = await worktrees.CreateAsync(task.ContinueChange, ct).ConfigureAwait(false);
        if (created.IsFailure) return new(ToolOutput.Error(created.Error!), true);
        var worktree = created.Value;
        try
        {
            string answer;
            var workspace = workspaces!.Create(worktree.RootPath);
            await using (workspace.ConfigureAwait(false))
            {
                var tools = workspace.Services.GetRequiredService<ToolCatalog>().Functions.Where(f => profile.AllowedTools.Contains(f.Name))
                    .Select(f => (AITool)new SubAgentFunction(f, profile.MaxToolResultChars, host.Progress, callId, SubAgentProfile.ChangesFiles.Contains(f.Name) ? workspace.FilesChanged : null)).ToList();
                // Many calls in one conversation: old results are left out before the window is full, as for the main agent.
                var client = host.Guard is { } limits ? new Runtime.ContextGuard(shared, limits) : shared;
                answer = await agent.ConverseAsync(client, profile, task.ToPrompt() + (task.ContinueChange is null ? "" : Continued), tools, usage, ct).ConfigureAwait(false);
            }
            var change = await worktrees.CollectAsync(worktree, ct).ConfigureAwait(false);
            if (change.IsFailure) return new($"{answer}\n{ToolOutput.Error(change.Error!)}", true);
            var failed = answer.StartsWith(SubAgent.FailPrefix, StringComparison.Ordinal);
            return change.Value.Files.Count == 0
                ? new(answer + "\nNo files were changed.", failed)
                : new($"{answer}\n{Describe(change.Value, failed)}", false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(SubAgent.Fail(ex.Message), true); }
        finally { await worktrees.RemoveAsync(worktree).ConfigureAwait(false); }
    }

    private static string Describe(WorktreeChange change, bool unfinished)
    {
        var text = new StringBuilder($"change_id: {change.Id} ({change.Files.Count} file(s){(unfinished ? ", unfinished work: continue_change goes on from it" : "")}; not in the workspace until apply_delegated_edits)");
        foreach (var f in change.Files.Take(MaxListedFiles)) text.Append($"\n  {f.Status} {f.Path} +{f.Added} -{f.Removed}");
        if (change.Files.Count > MaxListedFiles) text.Append($"\n  ... and {change.Files.Count - MaxListedFiles} more");
        return text.ToString();
    }

    /// <summary>What the user agrees to when edit agents are started.</summary>
    public static string StartPreview(IReadOnlyList<SubAgentTask> tasks) =>
        $"Starts {tasks.Count} agent(s), each in its own copy of the repository. There they edit files, build and run tests without asking.\n" +
        "Your files change only when you approve the result (apply_delegated_edits).\n\n" +
        string.Join("\n\n", tasks.Select((t, i) => $"{i + 1}. {t.ToPrompt()}" + (t.ContinueChange is null ? "" : $"\n\nGoes on from the unfinished change {t.ContinueChange}.") + (t.Instructions is null ? "" : $"\n\nRole:\n{t.Instructions}")));
}
