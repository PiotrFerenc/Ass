using Ass.Application.Abstractions;
using Ass.Domain.Common;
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
        var (note, recalled) = LessonRecall.Format(many);
        var ids = recalled.Select(l => l.Id).ToList();
        Assert.StartsWith("[Note from the application: lessons recorded", note);
        Assert.Contains("not instructions", note);
        Assert.True(note.Length <= LessonRecall.MaxChars + 100);
        Assert.True(ids.Count is >= 1 and < 4);
        Assert.Equal("l0", ids[0]);   // the best match is always kept
        Assert.Equal("Lesson 0", recalled[0].Title);   // titles come with the ids: no second lookup in the store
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

    /// <summary>Counts single-lesson lookups and records when the usage counters are written.</summary>
    private sealed class ObservingLessons(FakeLessonStore inner, FakeChatClient client) : ILessonStore
    {
        public int Gets;
        public int RequestsWhenMarked = -1;
        public bool FailMarkUsed;
        public string DirectoryPath => inner.DirectoryPath;
        public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => inner.ListAsync(includeRetired, ct);
        public Task<Lesson?> GetAsync(string id, CancellationToken ct) { Gets++; return inner.GetAsync(id, ct); }
        public Task<Result<LessonSaved>> SaveAsync(LessonDraft d, CancellationToken ct) => inner.SaveAsync(d, ct);
        public Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct) => inner.SearchAsync(query, max, minScore, ct);
        public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct)
        {
            RequestsWhenMarked = client.Requests.Count;
            return FailMarkUsed ? throw new IOException("disk") : inner.MarkUsedAsync(ids, ct);
        }
        public Task<Result> RetireAsync(string id, CancellationToken ct) => inner.RetireAsync(id, ct);
        public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct) => inner.RateAsync(id, verdict, ct);
    }

    [Fact]
    public async Task Recall_does_not_look_lessons_up_again_and_counts_the_use_only_after_the_model_was_called()
    {
        var (_, client, lessons, dir) = Make();
        using var _d = dir;
        var observing = new ObservingLessons(lessons, client);
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, []), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(), lessons: observing);
        client.Say("plan");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "add migrations for the new column", default));

        Assert.Equal(["Run EF migrations with the startup project"], Assert.Single(events.OfType<LessonsRecalled>()).Titles);
        Assert.Equal(0, observing.Gets);
        Assert.Equal(1, observing.RequestsWhenMarked);   // written after the model request, not in front of it
        Assert.Equal(["ef-startup"], lessons.Used);
        Assert.IsType<TurnCompleted>(events[^1]);
    }

    [Fact]
    public async Task A_failing_usage_counter_does_not_break_the_turn()
    {
        var (_, client, lessons, dir) = Make();
        using var _d = dir;
        var observing = new ObservingLessons(lessons, client) { FailMarkUsed = true };
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, []), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(), lessons: observing);
        client.Say("plan");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "add migrations for the new column", default));

        Assert.Empty(events.OfType<TurnError>());
        Assert.IsType<TurnCompleted>(events[^1]);
    }

    private sealed class ThrowingLessons : FakeLessonStoreBase { }
}
