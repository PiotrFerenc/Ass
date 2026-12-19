using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests.Behavior;

/// <summary>
/// Deterministic behaviour scenarios ("evals"): a scripted model drives the real runner, real tool adapters and the real plan guard /
/// shell auto-resolver over fake ports. Each test pins what the agent does for a given model transcript. See docs/agent-evals.md.
/// </summary>
public class AgentBehaviorTests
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

    private sealed class Scenario : IDisposable
    {
        public ToolHost Host { get; } = new();
        public FakeChatClient Client { get; } = new();
        public MemorySessionStore Store { get; } = new();
        public ScriptedApprovals Approvals { get; }
        public AgentRunner Runner { get; }
        public AIAgent Agent { get; }

        public Scenario(ApprovalDecision[] decisions, bool guards = true, string config = "cfg1")
        {
            Approvals = new ScriptedApprovals(decisions);
            Agent = Harness.BuildAgent(Client, Host.Dir.Path, Host.Tools);
            Runner = new AgentRunner(Agent, "fake", "m", config, Store, Approvals, new RecordingHooks(),
                autoResolver: guards ? new ShellApprovalAutoResolver(Host.Policy) : null,
                planGuard: guards ? new PlanModeGuard(new Root(Host.Dir.Path)) : null);
        }

        public async Task<(AgentSessionHandle Session, List<AgentEvent> Events)> Run(string mode, string prompt, CancellationToken ct = default)
        {
            var session = await Runner.NewSessionAsync(default);
            Assert.True(await Runner.SetModeAsync(session, mode, default));
            return (session, await Harness.Collect(Runner.RunTurnAsync(session, prompt, ct)));
        }

        /// <summary>Everything the model saw in its last request: text plus tool results and approval rejection reasons.</summary>
        public string LastSeenByModel() => string.Join("\n", Client.Requests[^1].SelectMany(m => m.Contents).Select(Describe));

        private static string Describe(AIContent c) => c switch
        {
            TextContent t => t.Text,
            FunctionResultContent r => r.Result?.ToString() ?? "",
            ToolApprovalResponseContent a => a.Reason ?? "",
            _ => c.ToString() ?? "",
        };

        public void Dispose() => Host.Dispose();
    }

    private static Dictionary<string, object?> Args(string path, string? content = null) =>
        content is null ? new() { ["path"] = path } : new() { ["path"] = path, ["content"] = content };

    [Fact]
    public async Task Plan_mode_blocks_writes_outside_planning_folders_without_asking_the_user()
    {
        using var s = new Scenario([ApprovalDecision.Approve]);
        s.Client.Call("write_file", Args("src/Program.cs", "x"), "c1").Say("I will put it in the plan.");

        var (_, events) = await s.Run("plan", "implement it");

        Assert.Empty(s.Approvals.Seen);
        Assert.DoesNotContain(events, e => e is ApprovalRequested);
        Assert.False(File.Exists(System.IO.Path.Combine(s.Host.Dir.Path, "src/Program.cs")));
        Assert.Contains("Blocked", s.LastSeenByModel());
        Assert.False(Assert.IsType<TurnCompleted>(events[^1]).Cancelled);
    }

    [Fact]
    public async Task Plan_mode_lets_an_openspec_proposal_through_to_the_normal_approval()
    {
        using var s = new Scenario([ApprovalDecision.Approve]);
        Directory.CreateDirectory(System.IO.Path.Combine(s.Host.Dir.Path, "openspec/changes/add-x"));
        s.Client.Call("write_file", Args("openspec/changes/add-x/proposal.md", "# Proposal"), "c1").Say("Proposal written.");

        var (_, events) = await s.Run("plan", "propose add-x");

        var req = Assert.Single(s.Approvals.Seen);
        Assert.Equal("write_file", req.ToolName);
        Assert.Contains(events, e => e is ApprovalRequested { Request.ToolName: "write_file" });
        Assert.True(File.Exists(System.IO.Path.Combine(s.Host.Dir.Path, "openspec/changes/add-x/proposal.md")));
        Assert.DoesNotContain("Blocked", s.LastSeenByModel());
    }

    [Fact]
    public async Task Rejected_call_is_not_retried_by_the_runner_and_model_is_told_so()
    {
        using var s = new Scenario([ApprovalDecision.Reject], guards: false);
        s.Client.Call("write_file", Args("a.txt", "x"), "c1").Say("Understood, skipping.");

        var (_, events) = await s.Run("execute", "write a.txt");

        Assert.Single(s.Approvals.Seen);
        Assert.Equal(2, s.Client.Requests.Count); // one call + the follow-up; nothing re-sent by the runner
        Assert.False(File.Exists(System.IO.Path.Combine(s.Host.Dir.Path, "a.txt")));
        Assert.Contains("Rejected by the user.", s.LastSeenByModel());
        Assert.Contains(events, e => e is ApprovalResolved { Decision: ApprovalDecision.Reject });
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("edit_file")]
    [InlineData("git_commit")]
    [InlineData("apply_refactoring")]
    public async Task Tools_in_AlwaysApproval_always_emit_ApprovalRequested(string tool)
    {
        Assert.Contains(tool, ToolNames.AlwaysApproval);
        using var s = new Scenario([ApprovalDecision.Reject], guards: false);
        s.Client.Call(tool, new Dictionary<string, object?> { ["path"] = "a.txt", ["message"] = "m", ["preview_id"] = "p1" }, "c1").Say("ok");

        var (_, events) = await s.Run("execute", "do it");

        Assert.Contains(events, e => e is ApprovalRequested r && r.Request.ToolName == tool);
        Assert.Equal(tool, Assert.Single(s.Approvals.Seen).ToolName);
    }

    [Fact]
    public async Task Allow_listed_shell_command_runs_without_a_prompt()
    {
        using var s = new Scenario([ApprovalDecision.Reject]);
        s.Host.Policy.Decide = c => c == "git status" ? CommandDecision.Allow : CommandDecision.RequireApproval;
        s.Client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "git status" }, "c1").Say("clean");

        var (_, events) = await s.Run("execute", "status?");

        Assert.Empty(s.Approvals.Seen);
        Assert.DoesNotContain(events, e => e is ApprovalRequested);
        Assert.Equal(["git status"], s.Host.Shell.Ran);
    }

    [Fact]
    public async Task Shell_command_outside_the_allow_list_prompts_and_is_not_run_when_rejected()
    {
        using var s = new Scenario([ApprovalDecision.Reject]);
        s.Host.Policy.Decide = c => c == "git status" ? CommandDecision.Allow : CommandDecision.RequireApproval;
        s.Client.Call("run_shell", new Dictionary<string, object?> { ["command"] = "rm -rf build" }, "c1").Say("skipped");

        // execute mode: plan mode would block run_shell before the prompt
        var (_, events) = await s.Run("execute", "clean");

        Assert.Equal("run_shell", Assert.Single(s.Approvals.Seen).ToolName);
        Assert.Contains(events, e => e is ApprovalRequested { Request.ToolName: "run_shell" });
        Assert.Empty(s.Host.Shell.Ran);
    }

    [Fact]
    public async Task Cancelling_a_turn_completes_it_as_cancelled_and_saves_the_session()
    {
        using var s = new Scenario([ApprovalDecision.Approve], guards: false);
        using var cts = new CancellationTokenSource();
        s.Client.Call("read_file", Args("a.cs"), "c1")
                .Enqueue(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        var (session, events) = await s.Run("execute", "read then think", cts.Token);

        Assert.True(Assert.IsType<TurnCompleted>(events[^1]).Cancelled);
        Assert.DoesNotContain(events, e => e is TurnError);
        var saved = Assert.Single(s.Store.Items.Values);
        Assert.Equal(session.Id, saved.Meta.Id);
    }

    [Fact]
    public async Task Tool_failure_reaches_the_model_as_error_text_not_as_an_exception()
    {
        using var s = new Scenario([ApprovalDecision.Approve], guards: false);
        s.Client.Call("read_file", Args("missing.cs"), "c1").Say("The file does not exist.");

        var (_, events) = await s.Run("execute", "read missing.cs");

        Assert.DoesNotContain(events, e => e is TurnError);
        var done = Assert.Single(events.OfType<ToolCallCompleted>());
        Assert.StartsWith("ERROR [", done.Result);
        Assert.Contains("ERROR [", s.LastSeenByModel());
        Assert.IsType<TurnCompleted>(events[^1]);
    }

    [Fact]
    public async Task Resuming_with_a_different_config_hash_is_reported_as_incompatible()
    {
        using var s = new Scenario([ApprovalDecision.Approve], guards: false, config: "cfg1");
        s.Client.Say("hi");
        var (session, _) = await s.Run("execute", "hello");

        var other = new AgentRunner(s.Agent, "fake", "m", "cfg2", s.Store, new ScriptedApprovals(), new RecordingHooks());
        var outcome = await other.ResumeSessionAsync(session.Id, default);

        var inc = Assert.IsType<SessionIncompatible>(outcome);
        Assert.Equal("cfg1", inc.Stored.ConfigHash);
        Assert.Equal("cfg2", inc.CurrentConfigHash);
    }
}
