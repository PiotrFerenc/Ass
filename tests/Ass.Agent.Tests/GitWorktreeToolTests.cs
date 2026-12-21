using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class GitWorktreeToolTests
{
    private sealed class Calls { public List<string> Seen { get; } = []; }

    private static ToolHost Host(Calls? calls = null, Error? fail = null, string prefix = "") => new(s => s.AddSingleton(PortProxy.Create<IGitService>((name, args) =>
    {
        calls?.Seen.Add(name + "(" + string.Join(", ", (args ?? []).Take(Math.Max(0, (args?.Length ?? 1) - 1)).Select(a => a?.ToString() ?? "null")) + ")");
        return name switch
        {
            "ListWorktreesAsync" => Task.FromResult(fail is not null ? Result<GitWorktreeList>.Fail(fail) : Result<GitWorktreeList>.Ok(new GitWorktreeList(
            [
                new GitWorktree("/src/App", "main", "1111111aaaa", true, false, false, null),
                new GitWorktree("/src/App.worktrees/feat", "feat", "2222222bbbb", false, false, false, "feat"),
                new GitWorktree("/elsewhere/x", null, "3333333cccc", false, true, true, null),
            ], "/src/App.worktrees"))),
            "AddWorktreeAsync" => Task.FromResult(fail is not null ? Result<GitWorktreeAdded>.Fail(fail) : Result<GitWorktreeAdded>.Ok(new GitWorktreeAdded(
                (string)args![0]!, "/src/App.worktrees/" + args[0], (string?)args[1] ?? (string)args[0]!, args[1] is null, args[1] is null ? (string?)args[2] ?? "HEAD" : null,
                "/src/App.worktrees/" + args[0] + prefix))),
            "RemoveWorktreeAsync" => Task.FromResult(fail is not null ? Result<GitWorktreeRemoved>.Fail(fail)
                : Result<GitWorktreeRemoved>.Ok(new GitWorktreeRemoved((string)args![0]!, "/src/App.worktrees/" + args[0], "feat"))),
            _ => throw new NotSupportedException(name),
        };
    })));

    private static string N(string s) => s.ReplaceLineEndings("\n");

    // ---- catalog ----

    [Fact]
    public void Three_tools_exist_and_only_the_changing_ones_need_approval()
    {
        using var host = new ToolHost();
        Assert.Equal(["git_worktree_list", "git_worktree_add", "git_worktree_remove"], ToolNames.WorktreeAll);
        Assert.All(ToolNames.WorktreeAll, n => Assert.Contains(n, ToolNames.All));
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "git_worktree_list"));
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "git_worktree_add"));
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "git_worktree_remove"));
        Assert.DoesNotContain("git_worktree_list", ToolNames.AlwaysApproval);
    }

    [Fact]
    public void The_model_cannot_name_a_location()
    {
        using var host = new ToolHost();
        string[] Parameters(string tool) =>
            ((AIFunction)host.Tools.Single(t => t.Name == tool)).JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Empty(Parameters("git_worktree_list"));
        Assert.Equal(["name", "branch", "base"], Parameters("git_worktree_add"));
        Assert.Equal(["name", "discard_changes"], Parameters("git_worktree_remove"));
        var add = host.Tools.Single(t => t.Name == "git_worktree_add").Description;
        Assert.Contains("outside the workspace", add);
        Assert.Contains("cannot be read or edited", add);
    }

    // ---- output shapes ----

    [Fact]
    public async Task List_shows_one_worktree_per_line_with_branch_and_flags()
    {
        using var host = Host();
        Assert.Equal(
            "/src/App | branch main | main worktree\n" +
            "/src/App.worktrees/feat | branch feat | managed by Ass as 'feat'\n" +
            "/elsewhere/x | detached HEAD 3333333 | locked, prunable\n" +
            "Ass creates its worktrees in /src/App.worktrees (git_worktree_add); only those can be removed with git_worktree_remove.",
            N(await host.Call("git_worktree_list")));
    }

    [Fact]
    public async Task Add_returns_path_branch_how_to_work_there_and_that_it_is_out_of_reach()
    {
        var calls = new Calls();
        using var host = Host(calls);
        Assert.Equal(
            "Created worktree 'feat' at /src/App.worktrees/feat on the new branch 'feat' (from HEAD).\n" +
            "The user can work there by starting Ass in that directory: ass /src/App.worktrees/feat\n" +
            "It is outside this workspace: its files cannot be read or edited from this session.",
            N(await host.Call("git_worktree_add", ("name", "feat"))));
        Assert.Contains("on the new branch 'fix' (from origin/main).", await host.Call("git_worktree_add", ("name", "fix"), ("base", "origin/main")));
        Assert.Contains("at /src/App.worktrees/rel on the existing branch 'release/1'.", await host.Call("git_worktree_add", ("name", "rel"), ("branch", "release/1")));
        // Blank optional arguments mean "not given".
        Assert.Contains("on the new branch 'b' (from HEAD)", await host.Call("git_worktree_add", ("name", "b"), ("branch", " "), ("base", "")));
        Assert.Equal(["AddWorktreeAsync(feat, null, null)", "AddWorktreeAsync(fix, null, origin/main)", "AddWorktreeAsync(rel, release/1, null)", "AddWorktreeAsync(b, null, null)"], calls.Seen);
    }

    [Fact]
    public async Task Add_in_a_monorepo_names_the_solution_subdirectory_as_the_place_to_start()
    {
        using var host = Host(prefix: "/src/Sol");
        Assert.Equal(
            "Created worktree 'feat' at /src/App.worktrees/feat on the new branch 'feat' (from HEAD).\n" +
            "The worktree holds the whole repository; this solution directory is /src/App.worktrees/feat/src/Sol there.\n" +
            "The user can work there by starting Ass in that directory: ass /src/App.worktrees/feat/src/Sol\n" +
            "It is outside this workspace: its files cannot be read or edited from this session.",
            N(await host.Call("git_worktree_add", ("name", "feat"))));
    }

    [Fact]
    public async Task Remove_says_what_was_removed_and_that_the_branch_stays()
    {
        var calls = new Calls();
        using var host = Host(calls);
        Assert.Equal("Removed worktree 'feat' (/src/App.worktrees/feat). The branch 'feat' was kept.", await host.Call("git_worktree_remove", ("name", "feat")));
        await host.Call("git_worktree_remove", ("name", "feat"), ("discard_changes", true));
        Assert.Equal(["RemoveWorktreeAsync(feat, False)", "RemoveWorktreeAsync(feat, True)"], calls.Seen);
    }

    [Fact]
    public async Task Failures_are_error_text_with_the_code()
    {
        using var host = Host(fail: Error.Of("git.worktree_dirty", "The worktree 'feat' has uncommitted or untracked changes."));
        Assert.Equal("ERROR [git.worktree_dirty]: The worktree 'feat' has uncommitted or untracked changes.", await host.Call("git_worktree_remove", ("name", "feat")));
        Assert.StartsWith("ERROR [git.worktree_dirty]", await host.Call("git_worktree_add", ("name", "feat")));
        Assert.StartsWith("ERROR [git.worktree_dirty]", await host.Call("git_worktree_list"));
    }

    [Fact]
    public async Task Worktree_tools_take_no_checkpoint()
    {
        using var host = Host();
        await host.Call("git_worktree_list");
        await host.Call("git_worktree_add", ("name", "feat"));
        await host.Call("git_worktree_remove", ("name", "feat"), ("discard_changes", true));
        Assert.Equal(0, host.Checkpoints.Created);
    }

    // ---- approval previews ----

    private static IReadOnlyDictionary<string, object?> Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    [Fact]
    public async Task Preview_of_add_says_where_and_on_which_branch()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        Assert.Equal(
            "Create git worktree 'feat' outside the workspace (in '<repository>.worktrees' beside the repository, or in Ass:WorktreesDirectory), on a NEW branch 'feat' starting at HEAD.\n" +
            "The current working tree and branch are not changed.",
            await p.GetDiffAsync("git_worktree_add", Json("""{"name":"feat"}"""), default));
        Assert.Contains("on a NEW branch 'fix' starting at v1.", await p.GetDiffAsync("git_worktree_add", Json("""{"name":"fix","base":"v1"}"""), default));
        Assert.Contains("checking out the existing branch 'release/1'.", await p.GetDiffAsync("git_worktree_add", Json("""{"name":"rel","branch":"release/1"}"""), default));
    }

    [Fact]
    public async Task Preview_of_remove_says_in_plain_words_when_changes_will_be_lost()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        var plain = await p.GetDiffAsync("git_worktree_remove", Json("""{"name":"feat"}"""), default);
        Assert.Equal(
            "Remove git worktree 'feat' (its directory is deleted; the branch and its commits are kept).\n" +
            "Git refuses when the worktree has uncommitted or untracked changes, so nothing is lost.", plain);
        Assert.Equal(plain, await p.GetDiffAsync("git_worktree_remove", Json("""{"name":"feat","discard_changes":false}"""), default));

        var discard = await p.GetDiffAsync("git_worktree_remove", Json("""{"name":"feat","discard_changes":true}"""), default);
        Assert.Equal(
            "Remove git worktree 'feat' and DISCARD ITS CHANGES: every uncommitted and untracked file in that worktree will be lost. " +
            "They cannot be restored (/undo does not cover other worktrees).\n" +
            "The branch and its commits are kept. This call is asked for every time; \"always allow\" does not remember it.", discard);
    }

    // ---- "always allow" ----

    public static TheoryData<string, bool> DiscardArguments => new()
    {
        { """{"name":"feat"}""", false },
        { """{"name":"feat","discard_changes":false}""", false },
        { """{"name":"feat","discard_changes":null}""", false },
        { """{"name":"feat","discard_changes":"false"}""", false },
        { """{"name":"feat","discard_changes":true}""", true },
        { """{"name":"feat","discard_changes":"true"}""", true },
        { """{"name":"feat","discard_changes":"True"}""", true },
        // Anything that is not plainly "no" counts as "yes": it must never pass as harmless.
        { """{"name":"feat","discard_changes":1}""", true },
        { """{"name":"feat","discard_changes":"yes"}""", true },
        { """{"name":"feat","discard_changes":{}}""", true },
    };

    [Theory, MemberData(nameof(DiscardArguments))]
    public void A_discarding_removal_is_recognised_whatever_the_argument_looks_like(string json, bool discards)
    {
        Assert.Equal(discards, OneTimeApproval.IsRequired("git_worktree_remove", Json(json)));
        Assert.False(OneTimeApproval.IsRequired("git_worktree_add", Json(json)));
    }

    [Fact]
    public void Clr_typed_arguments_are_recognised_too()
    {
        Assert.True(OneTimeApproval.IsRequired("git_worktree_remove", new Dictionary<string, object?> { ["name"] = "x", ["discard_changes"] = true }));
        Assert.False(OneTimeApproval.IsRequired("git_worktree_remove", new Dictionary<string, object?> { ["name"] = "x", ["discard_changes"] = false }));
        Assert.False(OneTimeApproval.IsRequired("git_worktree_remove", null));
    }

    [Theory]
    [InlineData(ApprovalDecision.AlwaysApproveTool)]
    [InlineData(ApprovalDecision.AlwaysApproveToolWithArguments)]
    public void Always_allow_is_narrowed_for_worktree_removal(ApprovalDecision always)
    {
        var discard = Json("""{"name":"feat","discard_changes":true}""");
        var plain = Json("""{"name":"feat"}""");
        Assert.Equal(ApprovalDecision.Approve, OneTimeApproval.Narrow(always, "git_worktree_remove", discard));
        // A plain removal may be remembered, but only for these exact arguments: never for the whole tool.
        Assert.Equal(ApprovalDecision.AlwaysApproveToolWithArguments, OneTimeApproval.Narrow(always, "git_worktree_remove", plain));
        Assert.Equal(always, OneTimeApproval.Narrow(always, "git_commit", discard));
        Assert.Equal(ApprovalDecision.Reject, OneTimeApproval.Narrow(ApprovalDecision.Reject, "git_worktree_remove", discard));
        Assert.Equal(ApprovalDecision.Approve, OneTimeApproval.Narrow(ApprovalDecision.Approve, "git_worktree_remove", discard));
    }

    private static AITool RemoveTool(List<string> removed) => new ApprovalRequiredAIFunction(AIFunctionFactory.Create(
        (string name, bool discard_changes = false) => { removed.Add($"{name}:{discard_changes}"); return "removed"; }, "git_worktree_remove", "Removes a worktree"));

    [Theory]
    [InlineData(ApprovalDecision.AlwaysApproveTool)]
    [InlineData(ApprovalDecision.AlwaysApproveToolWithArguments)]
    public async Task Through_the_runner_a_discarding_removal_is_asked_every_time(ApprovalDecision always)
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var removed = new List<string>();
        var approvals = new ScriptedApprovals(always);
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [RemoveTool(removed)]), "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks());
        var discard = new Dictionary<string, object?> { ["name"] = "feat", ["discard_changes"] = true };
        client.Call("git_worktree_remove", discard, "c1").Say("one").Call("git_worktree_remove", discard, "c2").Say("two").Call("git_worktree_remove", discard, "c3").Say("three");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        var first = await Harness.Collect(runner.RunTurnAsync(session, "one", default));
        await Harness.Collect(runner.RunTurnAsync(session, "two", default));
        await Harness.Collect(runner.RunTurnAsync(session, "three", default));

        Assert.Equal(3, approvals.Seen.Count);
        Assert.Equal(["feat:True", "feat:True", "feat:True"], removed);
        // What the UI is told is what really happened: one approval, no standing rule.
        Assert.Contains(first, e => e is ApprovalResolved { Decision: ApprovalDecision.Approve });
        Assert.DoesNotContain(first, e => e is ApprovalResolved { Decision: ApprovalDecision.AlwaysApproveTool or ApprovalDecision.AlwaysApproveToolWithArguments });
    }

    [Theory]
    [InlineData(ApprovalDecision.AlwaysApproveTool)]
    [InlineData(ApprovalDecision.AlwaysApproveToolWithArguments)]
    public async Task Through_the_runner_a_remembered_plain_removal_never_covers_a_discarding_one(ApprovalDecision always)
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var removed = new List<string>();
        var approvals = new ScriptedApprovals(always, ApprovalDecision.Reject);
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [RemoveTool(removed)]), "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks());
        var plain = new Dictionary<string, object?> { ["name"] = "feat" };
        client.Call("git_worktree_remove", plain, "c1").Say("one")
              .Call("git_worktree_remove", plain, "c2").Say("two")
              .Call("git_worktree_remove", new Dictionary<string, object?> { ["name"] = "feat", ["discard_changes"] = true }, "c3").Say("three")
              .Call("git_worktree_remove", new Dictionary<string, object?> { ["name"] = "other" }, "c4").Say("four");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        foreach (var turn in new[] { "one", "two", "three", "four" }) await Harness.Collect(runner.RunTurnAsync(session, turn, default));

        // Asked for the first plain call, not for its repetition, and again for the discarding call and for another worktree (both rejected).
        Assert.Equal(3, approvals.Seen.Count);
        Assert.True(OneTimeApproval.IsRequired("git_worktree_remove", approvals.Seen[1].Arguments));
        Assert.Equal("other", approvals.Seen[2].Arguments!["name"]?.ToString());
        Assert.Equal(["feat:False", "feat:False"], removed);
    }

    // ---- plan mode ----

    [Fact]
    public async Task In_plan_mode_add_and_remove_are_blocked_without_a_prompt()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var removed = new List<string>();
        var approvals = new ScriptedApprovals(ApprovalDecision.Approve);
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [RemoveTool(removed)]), "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks(),
            planGuard: new PlanModeGuard(PortProxy.Create<IWorkspaceRoot>((name, _) => throw new NotSupportedException(name))));
        client.Call("git_worktree_remove", new Dictionary<string, object?> { ["name"] = "feat" }, "c1").Say("noted");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "remove it", default));

        Assert.Empty(approvals.Seen);
        Assert.Empty(removed);
        Assert.DoesNotContain(events, e => e is ApprovalRequested);
    }

    [Fact]
    public void Prompts_mention_the_tools_where_git_is_discussed()
    {
        var system = Ass.Agent.Prompt.SystemPromptBuilder.Build("/repo", null, "x");
        Assert.Contains("git_worktree_add", system);
        Assert.Contains("cannot read or edit its files from this session", system);
        // Plan mode: listing is among the things to read freely, adding and removing among the things not to do.
        var plan = Ass.Agent.Prompt.SystemPromptBuilder.PlanMode;
        Assert.Contains("`git_worktree_list`", plan);
        Assert.Contains("`git_worktree_add`/`git_worktree_remove`", plan);
    }
}
