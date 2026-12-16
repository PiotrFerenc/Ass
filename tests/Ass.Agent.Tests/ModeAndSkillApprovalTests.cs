using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Agent.Tests;

public class ModeAndSkillApprovalTests
{
    private sealed class MemTrust : ISkillTrustStore
    {
        public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => Task.FromResult(false);
        public Task TrustAsync(string key, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Yes : ISkillTrustPrompt
    {
        public ValueTask<bool> ConfirmAsync(SkillTrustRequest r, CancellationToken ct) => new(true);
    }

    [Fact]
    public async Task SetModeAsync_switches_the_session_mode_immediately_without_a_model_call()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var agent = Harness.BuildAgent(client, dir.Path, []);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks());
        var session = await runner.NewSessionAsync(default);
        var modes = agent.GetService<AgentModeProvider>()!;
        Assert.Equal("plan", await modes.GetModeAsync(session.Session));

        Assert.True(await runner.SetModeAsync(session, "execute", default));

        Assert.Equal("execute", await modes.GetModeAsync(session.Session));
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task SetModeAsync_returns_false_for_an_unknown_mode()
    {
        using var dir = new TempDir();
        var agent = Harness.BuildAgent(new FakeChatClient(), dir.Path, []);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks());
        var session = await runner.NewSessionAsync(default);

        Assert.False(await runner.SetModeAsync(session, "bogus", default));
    }

    [Fact]
    public async Task Switched_mode_is_visible_to_the_model_on_the_next_turn()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient().Say("ok");
        var agent = Harness.BuildAgent(client, dir.Path, []);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks());
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        await Harness.Collect(runner.RunTurnAsync(session, "go", default));

        var sent = client.Snapshots[0] + " " + client.Options[0]!.Instructions;
        Assert.Contains("execute", sent, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(AgentRunner Runner, FakeChatClient Client, ScriptedApprovals Approvals, TempDir Dir)> SkillRunner(params AITool[] extraTools)
    {
        var dir = new TempDir();
        var skillDir = Path.Combine(dir.Path, ".ass", "skills", "naming");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: naming\ndescription: Naming rules\n---\nUse PascalCase. TOKEN-99\n");
        var built = await new SkillsSourceProvider(new Sha256SkillSetHasher(), new MemTrust(), new Yes(), NullLoggerFactory.Instance)
            .BuildAsync(null, dir.Path, default);
        var client = new FakeChatClient();
        var opts = HarnessAgentFactory.BuildOptions(new AssSettings { Provider = "fake", Model = "m" }, dir.Path, null, extraTools, built.Source);
        var agent = client.AsHarnessAgent(opts, NullLoggerFactory.Instance,
            Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection()));
        var approvals = new ScriptedApprovals();
        return (new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks()), client, approvals, dir);
    }

    [Fact]
    public async Task Load_skill_is_auto_approved_without_prompting()
    {
        var (runner, client, approvals, dir) = await SkillRunner();
        using var _d = dir;
        client.Call("load_skill", new Dictionary<string, object?> { ["skillName"] = "naming" }, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "apply naming", default));

        Assert.Empty(approvals.Seen);
        Assert.DoesNotContain(events, e => e is ApprovalRequested);
        Assert.Contains(events, e => e is ToolCallCompleted { ToolName: "load_skill" } c && c.Result!.Contains("TOKEN-99"));
    }

    [Fact]
    public async Task Run_skill_script_still_requires_approval()
    {
        // The harness itself offers run_skill_script (approval-gated); it must never be auto-approved.
        var (runner, client, approvals, dir) = await SkillRunner();
        using var _d = dir;
        client.Call("run_skill_script", new Dictionary<string, object?> { ["skillName"] = "naming", ["scriptName"] = "x.sh" }, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "run it", default));

        Assert.Equal("run_skill_script", Assert.Single(approvals.Seen).ToolName);
        Assert.Contains(events, e => e is ApprovalRequested { Request.ToolName: "run_skill_script" });
    }
}
