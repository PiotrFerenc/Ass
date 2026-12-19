using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class RunnerGateTests
{
    private sealed class Root(string path) : IWorkspaceRoot
    {
        public string RootPath => path;
        public Result<string> Resolve(string p) => Result<string>.Ok(Path.GetFullPath(Path.Combine(path, p)));
        public string ToRelative(string abs) => Path.GetRelativePath(path, abs).Replace('\\', '/');
    }

    private sealed class Policy(Func<string, bool> builtIn) : ICommandPolicy, IBuiltInCommandCheck
    {
        public CommandEvaluation Evaluate(string command) => new(CommandDecision.Allow, "allow");
        public bool IsAllowedByBuiltInList(string command) => builtIn(command);
    }

    private static (AgentRunner Runner, AIAgent Agent, FakeChatClient Client, ScriptedApprovals Approvals, Harness.Counter Counter, TempDir Dir) Make(
        ScriptedApprovals approvals, Func<string, bool>? builtIn = null, params AITool[] extra)
    {
        var dir = new TempDir();
        var client = new FakeChatClient();
        var counter = new Harness.Counter();
        var shell = new ApprovalRequiredAIFunction(AIFunctionFactory.Create((string command) => { counter.Writes++; return "ran " + command; }, "run_shell", "shell"));
        var agent = Harness.BuildAgent(client, dir.Path, [shell, Harness.ReadTool(), .. extra]);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks(),
            autoResolver: new ShellApprovalAutoResolver(new Policy(builtIn ?? (_ => false))),
            planGuard: new PlanModeGuard(new Root(Path.GetFullPath(dir.Path))));
        return (runner, agent, client, approvals, counter, dir);
    }

    [Fact]
    public async Task Model_mode_set_to_execute_asks_the_user_and_rejection_keeps_plan_mode()
    {
        var (runner, agent, client, approvals, _, dir) = Make(new ScriptedApprovals(ApprovalDecision.Reject));
        using var _d = dir;
        client.Call("mode_set", new Dictionary<string, object?> { ["mode"] = "execute" }, "c1").Say("ok");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "go", default));

        Assert.Equal("mode_set", Assert.Single(approvals.Seen).ToolName);
        Assert.Equal("plan", await agent.GetService<AgentModeProvider>()!.GetModeAsync(session.Session));
        Assert.Contains(events, e => e is ApprovalResolved { Decision: ApprovalDecision.Reject });
    }

    [Fact]
    public async Task Model_mode_set_to_execute_is_kept_when_the_user_approves()
    {
        var (runner, agent, client, approvals, _, dir) = Make(new ScriptedApprovals(ApprovalDecision.Approve));
        using var _d = dir;
        client.Call("mode_set", new Dictionary<string, object?> { ["mode"] = "execute" }, "c1").Say("ok");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session, "go", default));

        Assert.Single(approvals.Seen);
        Assert.Equal("execute", await agent.GetService<AgentModeProvider>()!.GetModeAsync(session.Session));
    }

    [Fact]
    public async Task User_mode_command_needs_no_approval_and_a_redundant_model_mode_set_does_not_prompt()
    {
        var (runner, agent, client, approvals, _, dir) = Make(new ScriptedApprovals(ApprovalDecision.Reject));
        using var _d = dir;
        client.Call("mode_set", new Dictionary<string, object?> { ["mode"] = "execute" }, "c1").Say("ok");
        var session = await runner.NewSessionAsync(default);
        Assert.True(await runner.SetModeAsync(session, "execute", default));

        await Harness.Collect(runner.RunTurnAsync(session, "go", default));

        Assert.Empty(approvals.Seen);
        Assert.Equal("execute", await agent.GetService<AgentModeProvider>()!.GetModeAsync(session.Session));
    }

    [Fact]
    public async Task Plan_mode_blocks_a_user_allow_listed_shell_command_that_is_not_built_in()
    {
        var (runner, _, client, approvals, counter, dir) = Make(new ScriptedApprovals(ApprovalDecision.Approve), builtIn: _ => false);
        using var _d = dir;
        client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "rm -rf build" }, "c1").Say("noted");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session, "clean", default));

        Assert.Empty(approvals.Seen);
        Assert.Equal(0, counter.Writes);
    }

    [Fact]
    public async Task Plan_mode_still_auto_approves_built_in_read_only_commands_and_execute_mode_honours_the_user_allow_list()
    {
        var (runner, _, client, approvals, counter, dir) = Make(new ScriptedApprovals(ApprovalDecision.Approve), builtIn: c => c == "git status");
        using var _d = dir;
        client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "git status" }, "c1").Say("noted");
        var session = await runner.NewSessionAsync(default);
        await Harness.Collect(runner.RunTurnAsync(session, "status", default));
        Assert.Empty(approvals.Seen);
        Assert.Equal(1, counter.Writes);

        client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "make clean" }, "c2").Say("done");
        await runner.SetModeAsync(session, "execute", default);
        await Harness.Collect(runner.RunTurnAsync(session, "clean", default));
        Assert.Empty(approvals.Seen);
        Assert.Equal(2, counter.Writes);
    }

    [Fact]
    public async Task Repeating_the_same_call_with_the_same_result_aborts_the_turn_with_loop_detected()
    {
        var (runner, _, client, _, _, dir) = Make(new ScriptedApprovals(ApprovalDecision.Approve));
        using var _d = dir;
        for (var i = 0; i < 8; i++) client.Call("read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }, "c" + i);
        client.Say("never");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "loop", default));

        var err = Assert.Single(events.OfType<TurnError>());
        Assert.Equal("agent.loop_detected", err.Error.Code);
        Assert.Equal(AgentRunner.LoopThreshold, events.OfType<ToolCallCompleted>().Count());
        Assert.IsType<TurnCompleted>(events[^1]);
    }

    [Fact]
    public async Task Different_arguments_do_not_trigger_the_loop_detector()
    {
        var (runner, _, client, _, _, dir) = Make(new ScriptedApprovals(ApprovalDecision.Approve));
        using var _d = dir;
        for (var i = 0; i < 6; i++) client.Call("read_file", new Dictionary<string, object?> { ["path"] = "f" + i }, "c" + i);
        client.Say("done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "ok", default));

        Assert.DoesNotContain(events, e => e is TurnError);
    }
}
