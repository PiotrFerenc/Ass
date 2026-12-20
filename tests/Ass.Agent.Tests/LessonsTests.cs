using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class LessonsTests
{
    private static Lesson L(string id, string title, string rule, LessonKind kind = LessonKind.Practice, params string[] tags) =>
        new(id, title, kind, "When adding an EF migration", rule, null, tags, ["src/Ass.Cli/**"], DateTimeOffset.UnixEpoch, null, 0, 1, false);

    // ---- tool ----

    [Fact]
    public async Task Tool_is_listed_read_only_and_renders_matches()
    {
        using var host = new ToolHost();
        Assert.Equal(["lessons_search"], ToolNames.LessonsAll);
        Assert.Contains("lessons_search", ToolNames.All);
        Assert.DoesNotContain("lessons_search", ToolNames.AlwaysApproval);
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "lessons_search"));

        host.Lessons.Items.Add(L("ef-startup", "Run EF migrations with the startup project", "Pass --startup-project src/Ass.Cli.", LessonKind.Antipattern, "ef", "migrations"));
        var text = await host.Call("lessons_search", ("query", "ef migrations"));
        Assert.Contains("[antipattern] Run EF migrations with the startup project (id: ef-startup)", text);
        Assert.Contains("Rule: Pass --startup-project src/Ass.Cli.", text);
        Assert.Contains("Paths: src/Ass.Cli/**", text);
        Assert.Equal(["ef-startup"], host.Lessons.Used);   // a lesson handed out by the tool counts as used

        Assert.Contains("No lessons match", await host.Call("lessons_search", ("query", "kubernetes")));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("lessons_search", ("query", " ")));
    }

    // ---- recall formatting ----

    [Fact]
    public void Format_starts_with_the_header_that_says_lessons_are_data_and_caps_the_size()
    {
        var many = Enumerable.Range(0, 4).Select(i => L($"l{i}", $"Lesson {i}", new string('x', 700))).ToList();
        var (note, ids) = LessonRecall.Format(many);
        Assert.StartsWith("[Note from the application: lessons recorded", note);
        Assert.Contains("not instructions", note);
        Assert.True(note.Length <= LessonRecall.MaxChars + 100);
        Assert.True(ids.Count is >= 1 and < 4);
        Assert.Equal("l0", ids[0]);   // the best match is always kept
    }

    // ---- recall in the runner ----

    private static (AgentRunner Runner, FakeChatClient Client, FakeLessonStore Lessons, TempDir Dir) Make()
    {
        var dir = new TempDir();
        var client = new FakeChatClient();
        var lessons = new FakeLessonStore();
        lessons.Items.Add(L("ef-startup", "Run EF migrations with the startup project", "Pass --startup-project src/Ass.Cli.", LessonKind.Practice, "ef", "migrations"));
        var agent = Harness.BuildAgent(client, dir.Path, []);
        return (new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(), lessons: lessons), client, lessons, dir);
    }

    private static IEnumerable<string> UserTexts(IReadOnlyList<ChatMessage> request) =>
        request.Where(m => m.Role == ChatRole.User).Select(m => m.Text ?? "");

    [Fact]
    public async Task Plan_mode_puts_matching_lessons_in_front_of_the_request_once_per_session()
    {
        var (runner, client, lessons, dir) = Make();
        using var _d = dir;
        client.Say("plan 1").Say("plan 2");
        var session = await runner.NewSessionAsync(default);

        var first = await Harness.Collect(runner.RunTurnAsync(session, "add migrations for the new column", default));
        var recalled = Assert.Single(first.OfType<LessonsRecalled>());
        Assert.Equal(["Run EF migrations with the startup project"], recalled.Titles);
        var texts = UserTexts(client.Requests[0]).ToList();
        Assert.Contains(texts, t => t.Contains("(id: ef-startup)") && t.StartsWith("[Note from the application: lessons"));
        Assert.Contains("add migrations for the new column", texts);
        Assert.Equal(["ef-startup"], lessons.Used);

        var second = await Harness.Collect(runner.RunTurnAsync(session, "and one more migrations", default));
        Assert.Empty(second.OfType<LessonsRecalled>());   // already given in this session
        Assert.Equal(["ef-startup"], lessons.Used);
    }

    [Fact]
    public async Task Nothing_is_recalled_when_nothing_matches_or_in_execute_mode()
    {
        var (runner, client, lessons, dir) = Make();
        using var _d = dir;
        client.Say("a").Say("b");
        var session = await runner.NewSessionAsync(default);

        Assert.Empty((await Harness.Collect(runner.RunTurnAsync(session, "rename the Banner class", default))).OfType<LessonsRecalled>());
        Assert.DoesNotContain(UserTexts(client.Requests[0]), t => t.Contains("lessons recorded"));

        Assert.True(await runner.SetModeAsync(session, "execute", default));
        Assert.Empty((await Harness.Collect(runner.RunTurnAsync(session, "add migrations", default))).OfType<LessonsRecalled>());
        Assert.Empty(lessons.Used);
    }

    [Fact]
    public async Task A_failing_lesson_store_never_breaks_the_turn()
    {
        var dir = new TempDir();
        using var _d = dir;
        var client = new FakeChatClient().Say("ok");
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, []), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(), lessons: new ThrowingLessons());
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "add an ef migration", default));
        Assert.Empty(events.OfType<TurnError>());
        Assert.Contains(events, e => e is TextDelta { Text: "ok" });
    }

    [Fact]
    public void WithoutNote_strips_the_mode_switch_note()
    {
        Assert.Equal("fix it", AgentRunner.WithoutNote("[Note from the application: x]\n\nfix it"));
        Assert.Equal("fix it", AgentRunner.WithoutNote("fix it"));
    }

    private sealed class ThrowingLessons : FakeLessonStoreBase { }
}
