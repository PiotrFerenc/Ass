using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class PlanModeGuardTests
{
    private sealed class Root(string path) : IWorkspaceRoot
    {
        public string RootPath => path;
        public Result<string> Resolve(string p)
        {
            var full = Path.GetFullPath(Path.Combine(path, p));
            return full.StartsWith(path) ? full : Result<string>.Fail("path.outside_root", "outside");
        }
        public string ToRelative(string abs) => Path.GetRelativePath(path, abs).Replace('\\', '/');
    }

    private static IReadOnlyDictionary<string, object?> P(string path) => new Dictionary<string, object?> { ["path"] = path };

    [Theory]
    [InlineData("write_file", "openspec/changes/add-x/proposal.md")]
    [InlineData("edit_file", "openspec/changes/add-x/specs/auth/spec.md")]
    [InlineData("write_file", ".ass/plans/plan.md")]
    [InlineData("write_file", "./.ass/plans/sub/notes.md")]
    public void Planning_files_may_be_written(string tool, string path)
    {
        Assert.Null(new PlanModeGuard(new Root("/ws")).Reject(tool, P(path)));
    }

    [Theory]
    [InlineData("write_file", "src/Program.cs")]
    [InlineData("edit_file", "README.md")]
    [InlineData("write_file", "openspec/specs/auth/spec.md")]          // specs change only through archiving
    [InlineData("write_file", "openspec/changes/archive/2026-01-01-x/proposal.md")]
    [InlineData("write_file", ".ass/memory/x.md")]
    [InlineData("write_file", "openspec/changes/../../src/a.cs")]       // '..' escapes the allowed folder
    [InlineData("write_file", "../outside/openspec/changes/a.md")]
    [InlineData("write_file", "")]
    [InlineData("apply_refactoring", "")]
    [InlineData("apply_syntax_edit", "")]
    [InlineData("apply_project_edit", "")]
    [InlineData("copy_path", "")]
    [InlineData("move_path", "")]
    [InlineData("create_directory", "")]
    [InlineData("delete_path", ".ass/plans/x.md")]
    [InlineData("git_commit", "")]
    [InlineData("git_create_branch", "")]
    [InlineData("git_worktree_add", "")]
    [InlineData("git_worktree_remove", "")]
    [InlineData("nuget_add", "")]
    [InlineData("openspec_archive", "")]
    [InlineData("run_shell", "")]
    [InlineData("run_skill_script", "")]
    public void Everything_else_that_would_need_approval_is_blocked_with_an_explanation(string tool, string path)
    {
        var reason = new PlanModeGuard(new Root("/ws")).Reject(tool, path.Length == 0 ? null : P(path));
        Assert.NotNull(reason);
        Assert.Contains("plan mode is read-only", reason);
        Assert.Contains("mode_set", reason);
    }

    [Fact]
    public void All_always_approval_tools_are_blocked_in_plan_mode()
    {
        var guard = new PlanModeGuard(new Root("/ws"));
        foreach (var name in ToolNames.AlwaysApproval.Where(n => n is not (ToolNames.WriteFile or ToolNames.EditFile)))
            Assert.NotNull(guard.Reject(name, null));
    }

    // ---- through the runner --------------------------------------------------------------------

    private static (AgentRunner Runner, FakeChatClient Client, ScriptedApprovals Approvals, Harness.Counter Counter, TempDir Dir) Make()
    {
        var dir = new TempDir();
        var client = new FakeChatClient();
        var counter = new Harness.Counter();
        var agent = Harness.BuildAgent(client, dir.Path, [Harness.WriteTool(counter)]);
        var approvals = new ScriptedApprovals(ApprovalDecision.Approve);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks(),
            planGuard: new PlanModeGuard(new Root(Path.GetFullPath(dir.Path))));
        return (runner, client, approvals, counter, dir);
    }

    [Fact]
    public async Task In_plan_mode_a_source_write_is_rejected_without_a_prompt_and_the_tool_does_not_run()
    {
        var (runner, client, approvals, counter, dir) = Make();
        using var _d = dir;
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = "src/a.cs" }, "c1").Say("noted");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "change it", default));

        Assert.Empty(approvals.Seen);
        Assert.Equal(0, counter.Writes);
        Assert.DoesNotContain(events, e => e is ApprovalRequested);
        var lastRequest = client.Requests.Last().SelectMany(m => m.Contents).Select(c => c switch
        {
            FunctionResultContent r => r.Result?.ToString(),
            ToolApprovalResponseContent a => a.Reason,
            _ => null,
        }).Where(t => t is not null);
        Assert.Contains(lastRequest, t => t!.Contains("plan mode is read-only") && t.Contains("mode_set"));
    }

    [Fact]
    public async Task In_plan_mode_a_plan_file_still_goes_through_the_normal_approval()
    {
        var (runner, client, approvals, counter, dir) = Make();
        using var _d = dir;
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = ".ass/plans/p.md" }, "c1").Say("saved");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session, "save the plan", default));

        Assert.Equal(".ass/plans/p.md", Assert.Single(approvals.Seen).Arguments!["path"]?.ToString());
        Assert.Equal(1, counter.Writes);
    }

    [Fact]
    public async Task In_execute_mode_nothing_is_blocked()
    {
        var (runner, client, approvals, counter, dir) = Make();
        using var _d = dir;
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = "src/a.cs" }, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        await Harness.Collect(runner.RunTurnAsync(session, "change it", default));

        Assert.Single(approvals.Seen);
        Assert.Equal(1, counter.Writes);
    }
}
