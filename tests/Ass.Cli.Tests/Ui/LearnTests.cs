using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console.Testing;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Tests.Ui;

public class LearnTests
{
    // ---- journal ----

    [Fact]
    public void Journal_records_hard_signals_and_summarises_them()
    {
        var j = new SessionJournal();
        Assert.False(j.HasContent);
        j.RecordUser("add a migration");
        j.Record(new ToolCallStarted("1", "build_project", new Dictionary<string, object?> { ["path"] = "src/X.csproj" }));
        j.Record(new ToolCallCompleted("1", "build_project", "Build FAILED (exit code 1): 2 error(s)", false));
        j.Record(new ToolCallStarted("2", "edit_file", new Dictionary<string, object?> { ["path"] = "a.cs", ["new_text"] = new string('x', 5000) }));
        j.Record(new ToolCallCompleted("2", "edit_file", "ERROR [edit.no_match]: nope", false));
        j.Record(new ApprovalResolved("3", "write_file", AgentDecision.Reject, "put it\nin Lib"));
        j.RecordUser("no, use the other project");
        j.RecordUndo(true);
        j.Record(new TextDelta("Done, "));
        j.Record(new TextDelta("really."));
        j.Record(new TurnCompleted(false, 1, 1));

        var text = j.Render();
        Assert.True(j.HasContent);
        Assert.Contains("2 user message(s), 1 failed tool call(s), 1 failing build/test run(s), 1 rejected approval(s), 1 undo(s)", text);
        Assert.Contains("TOOL build_project(path=src/X.csproj) -> Build FAILED", text);
        Assert.Contains("new_text=<5000 chars>", text);
        Assert.DoesNotContain(new string('x', 100), text);
        Assert.Contains("USER (follow-up, may correct the agent): no, use the other project", text);
        Assert.Contains("USER REJECTED the call to write_file", text);
        Assert.Contains("; the user wrote: put it in Lib", text);
        Assert.Contains("ASSISTANT: Done, really.", text);
    }

    [Fact]
    public void Journal_is_bounded_and_keeps_the_newest_events_and_reset_clears_it()
    {
        var j = new SessionJournal();
        j.RecordUser("start");
        for (var i = 0; i < 2000; i++) j.Record(new ToolCallCompleted("c" + i, "read_file", new string('r', 70) + i, false));
        var text = j.Render(5000);
        Assert.True(text.Length <= 5200);
        Assert.Contains("1999", text);
        Assert.Contains("earlier events omitted", text);
        j.Reset();
        Assert.False(j.HasContent);
    }

    // ---- parsing the model's answer ----

    [Fact]
    public void ParseDrafts_accepts_object_array_and_surrounding_prose_and_skips_incomplete_items()
    {
        const string json = """
            Sure! {"lessons":[
              {"title":"Run EF with startup project","kind":"antipattern","situation":"s","rule":"Pass --startup-project","evidence":"e","tags":["ef"," "],"paths":["src/**"]},
              {"title":"No rule here"},
              {"rule":"no title"},
              "junk"]}
            """;
        var d = Assert.Single(ModelLessonLearner.ParseProposal(json)!.Drafts);
        Assert.Equal(LessonKind.Antipattern, d.Kind);
        Assert.Equal(["ef"], d.Tags);
        Assert.Equal(["src/**"], d.Paths);
        Assert.Single(ModelLessonLearner.ParseProposal("""[{"title":"t","rule":"r"}]""")!.Drafts);
        Assert.Empty(ModelLessonLearner.ParseProposal("""{"lessons":[]}""")!.Drafts);
        Assert.Equal(ModelLessonLearner.MaxLessons,
            ModelLessonLearner.ParseProposal("[" + string.Join(',', Enumerable.Range(0, 9).Select(i => $$"""{"title":"t{{i}}","rule":"r"}""")) + "]")!.Drafts.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json at all")]
    [InlineData("{\"lessons\": \"oops\"}")]
    [InlineData("{ broken")]
    public void ParseDrafts_returns_null_for_garbage(string reply) => Assert.Null(ModelLessonLearner.ParseProposal(reply));

    [Fact]
    public void Prompt_lists_existing_lessons_and_never_includes_secret_files()
    {
        var existing = new[] { new Lesson("ef-startup", "Run EF", LessonKind.Practice, "", "r", null, [], [], DateTimeOffset.UnixEpoch, null, 0, 1, false) };
        var diff = "diff --git a/appsettings.json b/appsettings.json\n+\"ApiKey\": \"sk-abcdefghijklmnopqrstuvwxyz\"\ndiff --git a/a.cs b/a.cs\n+int x;\n";
        var prompt = ModelLessonLearner.BuildPrompt("USER: hi", diff, existing);
        Assert.Contains("ef-startup: Run EF", prompt);
        Assert.Contains("<journal>\nUSER: hi", prompt);
        Assert.Contains("+int x;", prompt);
        Assert.DoesNotContain("sk-abcdefghijklmnop", prompt);
    }

    // ---- /learn ----

    private sealed class LearnerFake(Result<LearnProposal> answer) : ILessonLearner
    {
        public string? Journal { get; private set; }
        public string? Diff { get; private set; }
        public int Existing { get; private set; }
        public IReadOnlyList<Lesson> Recalled { get; private set; } = [];
        public Task<Result<LearnProposal>> ProposeAsync(string journal, string? diff, IReadOnlyList<Lesson> existing, IReadOnlyList<Lesson> recalled, CancellationToken ct)
        { Journal = journal; Diff = diff; Existing = existing.Count; Recalled = recalled; return Task.FromResult(answer); }
    }

    private sealed class StoreFake : ILessonStore
    {
        public List<LessonDraft> Saved { get; } = [];
        public List<string> Retired { get; } = [];
        public List<Lesson> Items { get; } = [];
        public string DirectoryPath => ".ass/lessons";
        public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => Task.FromResult<IReadOnlyList<Lesson>>(Items);
        public int Gets { get; private set; }
        public Task<Lesson?> GetAsync(string id, CancellationToken ct) { Gets++; return Task.FromResult(Items.FirstOrDefault(l => l.Id == id)); }
        public Task<Result<LessonSaved>> SaveAsync(LessonDraft d, CancellationToken ct)
        {
            Saved.Add(d);
            return Task.FromResult(Result<LessonSaved>.Ok(new LessonSaved(new Lesson("saved-" + Saved.Count, d.Title, d.Kind, d.Situation, d.Rule, d.Evidence, d.Tags, d.Paths, DateTimeOffset.UnixEpoch, null, 0, 1, false), false)));
        }
        public Task<IReadOnlyList<LessonMatch>> SearchAsync(string q, int max, int min, CancellationToken ct) => Task.FromResult<IReadOnlyList<LessonMatch>>([]);
        public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) => Task.CompletedTask;
        public Task<Result> RetireAsync(string id, CancellationToken ct) { Retired.Add(id); return Task.FromResult(Result.Ok()); }
        public List<(string Id, LessonVerdict Verdict)> Rated { get; } = [];
        public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct)
        {
            Rated.Add((id, verdict));
            var l = Items.FirstOrDefault(x => x.Id == id);
            if (l is null) return Task.FromResult(Result<Lesson>.Fail("lessons.not_found", id));
            l = verdict == LessonVerdict.Helped ? l with { Helped = l.Helped + 1 } : l with { Misled = l.Misled + 1 };
            Items[Items.FindIndex(x => x.Id == id)] = l;
            return Task.FromResult(Result<Lesson>.Ok(l));
        }
    }

    private sealed class ReaderFake(string reply) : ILineReader
    {
        public Task<string?> ReadAsync(string prompt, CancellationToken ct) => Task.FromResult<string?>(reply);
        public void SaveHistory() { }
    }

    private sealed class HealthFake(params StaleLesson[] stale) : ILessonHealth
    {
        public Task<IReadOnlyList<StaleLesson>> FindStaleAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<StaleLesson>>(stale);
    }

    private sealed class GitFake : IGitOperations
    {
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => Task.FromResult(Result<GitStatus>.Ok(new GitStatus("main", [])));
        public Task<Result<string>> DiffAsync(bool staged, CancellationToken ct) => Task.FromResult(Result<string>.Ok("diff --git a/a.cs b/a.cs\n+x\n"));
        public Task<Result<string>> CommitAsync(string message, CancellationToken ct) => Task.FromResult(Result<string>.Ok(""));
    }

    internal sealed class NoSession : ISessionControl, ISessionCatalog, IUndoAction
    {
        public AgentMode Mode => AgentMode.Plan;
        public string Model => "m";
        public IReadOnlyList<TodoItem> Todos => [];
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) => Task.CompletedTask;
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("c");
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "u"));
    }

    private static LessonDraft D(string title) => new(title, LessonKind.Antipattern, "when", "Do not do that", "it failed", ["ef"], []);

    private static (SlashContext Ctx, TestConsole C, SlashCommandRegistry R, StoreFake Store, LearnerFake Learner, SessionJournal Journal) Make(
        IReadOnlyList<LessonDraft> drafts, string keys = "", bool interactive = true, bool journalContent = true, string editReply = "", IReadOnlyList<LessonRating>? ratings = null)
    {
        var c = T.Console(interactive);
        foreach (var k in keys) c.Input.PushCharacter(k);
        var store = new StoreFake();
        var learner = new LearnerFake(Result<LearnProposal>.Ok(new LearnProposal(drafts, ratings ?? [])));
        var journal = new SessionJournal();
        if (journalContent) journal.RecordUser("add a migration");
        var s = new NoSession();
        var r = SlashCommandRegistry.CreateDefault();
        var services = new SlashServices { Lessons = store, Learner = learner, Journal = journal, Git = new GitFake(), Input = new ReaderFake(editReply) };
        return (new SlashContext(c, T.Theme(c), s, s, s, r, default, services), c, r, store, learner, journal);
    }

    [Fact]
    public async Task Learn_proposes_and_saves_only_what_the_user_approves()
    {
        var (ctx, c, r, store, learner, _) = Make([D("First"), D("Second"), D("Third")], keys: "ynq");   // save, skip, stop
        await r.TryExecuteAsync("/learn", ctx);

        Assert.Equal(["First"], store.Saved.Select(d => d.Title));
        Assert.Contains("3 proposed lesson(s). Nothing is saved until you approve it.", c.Output);
        Assert.Contains("saved as 'saved-1'", c.Output);
        Assert.Contains("USER: add a migration", learner.Journal);
        Assert.Contains("diff --git a/a.cs", learner.Diff);
    }

    [Fact]
    public async Task Learn_edit_replaces_the_rule_and_q_stops()
    {
        var (ctx, _, r, store, _, _) = Make([D("First"), D("Second")], keys: "eq", editReply: "My own rule");
        await r.TryExecuteAsync("/learn", ctx);
        var saved = Assert.Single(store.Saved);
        Assert.Equal("My own rule", saved.Rule);
        Assert.Equal("First", saved.Title);
    }

    [Fact]
    public async Task Learn_says_so_when_there_is_nothing_to_learn_or_to_save()
    {
        var (ctx, c, r, store, _, _) = Make([]);
        await r.TryExecuteAsync("/learn", ctx);
        Assert.Contains("No new lesson worth keeping", c.Output);

        var (ctx2, c2, r2, _, learner2, _) = Make([D("x")], journalContent: false);
        await r2.TryExecuteAsync("/learn", ctx2);
        Assert.Contains("Nothing to learn from yet", c2.Output);
        Assert.Null(learner2.Journal);

        var (ctx3, c3, r3, store3, _, _) = Make([D("x")], interactive: false);
        await r3.TryExecuteAsync("/learn", ctx3);
        Assert.Contains("needs an interactive console", c3.Output);
        Assert.Empty(store.Saved.Concat(store3.Saved));
    }

    [Fact]
    public async Task Learn_reports_model_failures()
    {
        var c = T.Console(true);
        var s = new NoSession();
        var ctx = new SlashContext(c, T.Theme(c), s, s, s, SlashCommandRegistry.CreateDefault(), default, new SlashServices
        {
            Lessons = new StoreFake(), Journal = Filled(),
            Learner = new LearnerFake(Result<LearnProposal>.Fail("learn.failed", "boom")),
        });
        await SlashCommandRegistry.CreateDefault().TryExecuteAsync("/learn", ctx);
        Assert.Contains("boom", c.Output);

        static SessionJournal Filled() { var j = new SessionJournal(); j.RecordUser("x"); return j; }
    }

    [Fact]
    public async Task Learn_list_show_and_forget()
    {
        var (ctx, c, r, store, _, _) = Make([]);
        store.Items.Add(new Lesson("ef-startup", "Run EF with startup project", LessonKind.Antipattern, "adding a migration", "Pass --startup-project", "it failed once", ["ef"], ["src/**"], DateTimeOffset.UnixEpoch, null, 3, 2, false));

        await r.TryExecuteAsync("/learn list", ctx);
        Assert.Contains("ef-startup [antipattern] Run EF with startup project (confirmed 2×, recalled 3×, helped 0×, misled 0×)", c.Output.ReplaceLineEndings(" ").Replace("  ", " "));

        await r.TryExecuteAsync("/learn show ef-startup", ctx);
        Assert.Contains("rule:     Pass --startup-project", c.Output);
        Assert.Contains("evidence: it failed once", c.Output);

        await r.TryExecuteAsync("/learn forget ef-startup", ctx);
        Assert.Equal(["ef-startup"], store.Retired);

        await r.TryExecuteAsync("/learn show nope", ctx);
        Assert.Contains("No lesson 'nope'", c.Output);
        await r.TryExecuteAsync("/learn bogus", ctx);
        Assert.Contains("Usage: /learn", c.Output);
    }

    private static Lesson Stored(string id, int helped = 0, int misled = 0) =>
        new(id, "Title " + id, LessonKind.Practice, "", "rule " + id, null, [], [], DateTimeOffset.UnixEpoch, null, 1, 1, false, helped, misled);

    // ---- stage 2: verdicts on recalled lessons ----

    [Fact]
    public async Task Learn_rates_the_recalled_lessons_after_confirmation_and_offers_to_retire_misleading_ones()
    {
        var (ctx, c, r, store, learner, journal) = Make([], keys: "yy",
            ratings: [new LessonRating("a", LessonVerdict.Helped, "avoided the wrong project"), new LessonRating("b", LessonVerdict.Misled, "dir was renamed"), new LessonRating("zzz", LessonVerdict.Helped, null)]);
        store.Items.Add(Stored("a"));
        store.Items.Add(Stored("b", helped: 0, misled: 1));   // this verdict makes it 2 misled vs 0 helped
        journal.Record(new LessonsRecalled(["Title a", "Title b"], ["a", "b"]));

        await r.TryExecuteAsync("/learn", ctx);

        Assert.Equal(["a", "b"], learner.Recalled.Select(l => l.Id));
        Assert.Equal(0, store.Gets);              // both were in the list /learn had already loaded
        Assert.Contains("helped  a: Title a — avoided the wrong project", c.Output);
        Assert.DoesNotContain("zzz", c.Output);   // ratings of lessons that were not recalled are ignored
        Assert.Equal([("a", LessonVerdict.Helped), ("b", LessonVerdict.Misled)], store.Rated);
        Assert.Equal(["b"], store.Retired);
        Assert.Contains("'b' misled the agent 2× (helped 0×). Retire it?", c.Output);
    }

    [Fact]
    public async Task Declining_the_verdicts_records_nothing()
    {
        var (ctx, _, r, store, _, journal) = Make([], keys: "n", ratings: [new LessonRating("a", LessonVerdict.Misled, null)]);
        store.Items.Add(Stored("a"));
        journal.Record(new LessonsRecalled(["Title a"], ["a"]));
        await r.TryExecuteAsync("/learn", ctx);
        Assert.Empty(store.Rated);
        Assert.Empty(store.Retired);
    }

    [Fact]
    public void ParseProposal_reads_ratings_and_drops_unknown_ids_bad_verdicts_and_duplicates()
    {
        const string json = """
            {"lessons":[],"ratings":[
              {"id":"a","verdict":"helped","note":"n"},{"id":"a","verdict":"misled"},
              {"id":"b","verdict":"ignored"},{"id":"x","verdict":"helped"},{"verdict":"helped"},{"id":"c","verdict":"MISLED"}]}
            """;
        var p = ModelLessonLearner.ParseProposal(json, new HashSet<string> { "a", "b", "c" })!;
        Assert.Equal([("a", LessonVerdict.Helped, "n"), ("c", LessonVerdict.Misled, null)], p.Ratings.Select(x => (x.LessonId, x.Verdict, x.Note)));
        Assert.Empty(ModelLessonLearner.ParseProposal("""{"lessons":[{"title":"t","rule":"r"}]}""")!.Ratings);
    }

    [Fact]
    public void Prompt_lists_the_recalled_lessons_for_rating()
    {
        var prompt = ModelLessonLearner.BuildPrompt("USER: hi", null, [], [Stored("a")]);
        Assert.Contains("shown to the agent before it planned", prompt);
        Assert.Contains("a: Title a - rule a", prompt);
        Assert.DoesNotContain("shown to the agent", ModelLessonLearner.BuildPrompt("USER: hi", null, [], []));
    }

    // ---- stage 2: prune ----

    [Fact]
    public async Task Prune_retires_only_what_the_user_confirms()
    {
        var (ctx, c, r, store, _, _) = Make([], keys: "yn");
        var s1 = new StaleLesson(Stored("old"), ["never recalled in 120 days"]);
        var s2 = new StaleLesson(Stored("dead"), ["none of its paths exist any more: src/Gone"]);
        var services = new SlashServices { Lessons = store, LessonHealth = new HealthFake(s1, s2) };
        var ctx2 = new SlashContext(ctx.Console, ctx.Theme, ctx.Session, ctx.Sessions, ctx.Undo, r, default, services);

        await r.TryExecuteAsync("/learn prune", ctx2);

        Assert.Equal(["old"], store.Retired);
        Assert.Contains("stale:    never recalled in 120 days", c.Output);
        Assert.Contains("Retired 1 lesson(s).", c.Output);
    }

    [Fact]
    public async Task Prune_and_list_report_health()
    {
        var (ctx, c, r, store, _, _) = Make([]);
        var healthy = new SlashContext(ctx.Console, ctx.Theme, ctx.Session, ctx.Sessions, ctx.Undo, r, default, new SlashServices { Lessons = store, LessonHealth = new HealthFake() });
        await r.TryExecuteAsync("/learn prune", healthy);
        Assert.Contains("All lessons look healthy.", c.Output);

        store.Items.Add(Stored("old"));
        var withStale = new SlashContext(ctx.Console, ctx.Theme, ctx.Session, ctx.Sessions, ctx.Undo, r, default,
            new SlashServices { Lessons = store, LessonHealth = new HealthFake(new StaleLesson(Stored("old"), ["x"])) });
        await r.TryExecuteAsync("/learn list", withStale);
        Assert.Contains("1 lesson(s) look stale: run /learn prune", c.Output);
    }

    // ---- stage 2: hint ----

    [Fact]
    public void The_journal_suggests_learn_once_per_batch_of_failures_and_after_an_undo()
    {
        var j = new SessionJournal();
        j.RecordUser("x");
        Assert.Null(j.TakeLearnHint());
        j.Record(new ToolCallCompleted("1", "edit_file", "ERROR [x]: no", false));
        Assert.Null(j.TakeLearnHint());                       // one signal is not enough
        j.Record(new ApprovalResolved("2", "write_file", AgentDecision.Reject));
        Assert.Contains("2 failed or rejected step(s); /learn", j.TakeLearnHint());
        Assert.Null(j.TakeLearnHint());                       // once

        j.RecordUndo(true);
        Assert.NotNull(j.TakeLearnHint());                    // an undo alone is a strong signal
        j.Record(new ToolCallCompleted("3", "edit_file", "ERROR [x]: no", false));
        j.Record(new ToolCallCompleted("4", "edit_file", "ERROR [x]: no", false));
        j.MarkLearned();                                      // /learn looked at them
        Assert.Null(j.TakeLearnHint());
    }

    [Fact]
    public void The_journal_remembers_recalled_lessons_until_reset()
    {
        var j = new SessionJournal();
        j.Record(new LessonsRecalled(["T"], ["a", "b"]));
        j.Record(new LessonsRecalled(["T"], ["b", "c"]));
        Assert.Equal(["a", "b", "c"], j.RecalledLessonIds);
        j.Reset();
        Assert.Empty(j.RecalledLessonIds);
    }
}
