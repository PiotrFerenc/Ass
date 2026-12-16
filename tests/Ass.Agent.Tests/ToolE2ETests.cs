using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class ToolE2ETests
{
    private static (AgentRunner Runner, FakeChatClient Client, ToolHost Host) Make(ScriptedApprovals approvals)
    {
        var host = new ToolHost();
        var client = new FakeChatClient();
        var agent = Harness.BuildAgent(client, host.Dir.Path, host.Tools);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), approvals, host.Services.GetRequiredService<IAgentTurnHooks>(),
            host.Services.GetRequiredService<IApprovalPreviewProvider>(), autoResolver: host.Services.GetRequiredService<IApprovalAutoResolver>());
        return (runner, client, host);
    }

    private static Dictionary<string, object?> EditArgs() => new() { ["path"] = "a.txt", ["old_text"] = "hello", ["new_text"] = "bye" };

    [Fact]
    public async Task Edit_file_approved_shows_diff_and_changes_file()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Approve);
        var (runner, client, host) = Make(approvals);
        using var _ = host;
        var file = Path.Combine(host.Dir.Path, "a.txt");
        File.WriteAllText(file, "hello");
        client.Call("edit_file", EditArgs(), "c1").Say("done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "edit", default));

        var req = Assert.Single(approvals.Seen);
        Assert.Equal("edit_file", req.ToolName);
        Assert.Contains("-hello", req.DiffText);
        Assert.Contains("+bye", req.DiffText);
        Assert.Equal("bye", File.ReadAllText(file));
        Assert.Contains(events, e => e is ToolCallCompleted { ToolName: "edit_file", IsError: false });
    }

    [Fact]
    public async Task Edit_file_rejected_leaves_file_untouched()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Reject);
        var (runner, client, host) = Make(approvals);
        using var _ = host;
        var file = Path.Combine(host.Dir.Path, "a.txt");
        File.WriteAllText(file, "hello");
        client.Call("edit_file", EditArgs(), "c1").Say("ok");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session, "edit", default));

        Assert.Single(approvals.Seen);
        Assert.Equal("hello", File.ReadAllText(file));
    }

    [Fact]
    public async Task Allowed_shell_command_runs_without_prompt_and_unknown_one_prompts()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Reject);
        var (runner, client, host) = Make(approvals);
        using var _ = host;
        host.Policy.Decide = c => c == "ls" ? CommandDecision.Allow : CommandDecision.RequireApproval;
        client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "ls" }, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session, "go", default));
        Assert.Equal(["ls"], host.Shell.Ran);
        Assert.Empty(approvals.Seen);

        // second call needs approval; the script only had two model steps, so run another turn
        client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "make" }, "c3").Say("done2");
        await Harness.Collect(runner.RunTurnAsync(session, "again", default));
        Assert.Equal("make", Assert.Single(approvals.Seen).Arguments!["command"]);
        Assert.Equal(["ls"], host.Shell.Ran);
    }

    [Fact]
    public async Task Denied_shell_command_returns_error_without_prompt()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Approve);
        var (runner, client, host) = Make(approvals);
        using var _ = host;
        host.Policy.Decide = _ => CommandDecision.Deny;
        client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "rm -rf /" }, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "go", default));

        Assert.Empty(approvals.Seen);
        Assert.Empty(host.Shell.Ran);
        Assert.Contains(events, e => e is ToolCallCompleted { ToolName: "run_shell", Result: not null } c && c.Result!.Contains("command.denied"));
    }
}
