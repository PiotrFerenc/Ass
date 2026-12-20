using Ass.Agent.Runtime;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class VerificationGateTests
{
    private static (AgentRunner Runner, FakeChatClient Client, TempDir Dir, Harness.Counter Counter) Make(string buildResult = "Build succeeded.")
    {
        var dir = new TempDir();
        var client = new FakeChatClient();
        var counter = new Harness.Counter();
        var edit = AIFunctionFactory.Create((string path) => "edited " + path, "edit_file", "edit");
        var build = AIFunctionFactory.Create(() => { counter.Writes++; return buildResult; }, "build_project", "build");
        var agent = Harness.BuildAgent(client, dir.Path, [Harness.ReadTool(), edit, build]);
        var runner = new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(ApprovalDecision.Approve), new RecordingHooks());
        return (runner, client, dir, counter);
    }

    private static readonly Dictionary<string, object?> Path = new() { ["path"] = "a.cs" };

    [Fact]
    public async Task Execute_mode_edit_without_build_triggers_one_reminder_then_ends()
    {
        var (runner, client, dir, _) = Make();
        using var _d = dir;
        client.Call("edit_file", Path, "c1").Say("done").Say("still done");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "fix", default));

        Assert.Single(events.OfType<VerificationRequested>());
        Assert.Equal(3, client.Requests.Count);
        Assert.Contains("did not build", client.Snapshots[2]);
        Assert.IsType<TurnCompleted>(events[^1]);
    }

    [Fact]
    public async Task Build_after_edit_means_no_reminder()
    {
        var (runner, client, dir, _) = Make();
        using var _d = dir;
        client.Call("edit_file", Path, "c1").Call("build_project", null, "c2").Say("done");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "fix", default));

        Assert.Empty(events.OfType<VerificationRequested>());
        Assert.Equal(3, client.Requests.Count);
    }

    [Fact]
    public async Task Failed_build_does_not_count_as_verification()
    {
        var (runner, client, dir, _) = Make("Build FAILED (exit code 1): 1 error(s), 0 warning(s).");
        using var _d = dir;
        client.Call("edit_file", Path, "c1").Call("build_project", null, "c2").Say("done").Say("ok");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "fix", default));

        Assert.Single(events.OfType<VerificationRequested>());
    }

    [Fact]
    public async Task No_edits_or_plan_mode_means_no_reminder()
    {
        var (runner, client, dir, _) = Make();
        using var _d = dir;
        client.Call("read_file", Path, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);
        await runner.SetModeAsync(session, "execute", default);
        Assert.Empty((await Harness.Collect(runner.RunTurnAsync(session, "look", default))).OfType<VerificationRequested>());

        client.Call("edit_file", Path, "c2").Say("done");
        await runner.SetModeAsync(session, "plan", default);
        Assert.Empty((await Harness.Collect(runner.RunTurnAsync(session, "edit", default))).OfType<VerificationRequested>());
    }
}
