using Ass.Agent.Skills;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

/// <summary>A catalog with a fixed answer. Current lags behind until a refresh, like the real one.</summary>
internal sealed class FakeSkillCatalog : ISkillCatalog
{
    public const string UserDir = "/home/u/.ass/skills";
    public const string ProjectDir = "/w/.ass/skills";

    public FakeSkillCatalog(params SkillInfo[] skills) => Next = Current = Snapshot(skills);

    public static SkillCatalogSnapshot Snapshot(SkillInfo[] skills, ProjectSkillsStatus status = ProjectSkillsStatus.NoProjectSkills, string? problem = null) =>
        new(skills, status, UserDir, ProjectDir, problem);

    public static SkillInfo User(string name, string description = "Does things") => new(name, description, SkillOrigin.User, $"{UserDir}/{name}");
    public static SkillInfo Project(string name, string description = "Does project things") => new(name, description, SkillOrigin.Project, $"{ProjectDir}/{name}");

    /// <summary>What the next refresh finds.</summary>
    public SkillCatalogSnapshot Next { get; set; }
    public SkillCatalogSnapshot Current { get; private set; }
    public int Refreshes { get; private set; }
    public bool CancelRefresh { get; set; }

    public Task<SkillCatalogSnapshot> RefreshAsync(CancellationToken ct)
    {
        if (CancelRefresh) throw new OperationCanceledException();
        Refreshes++;
        return Task.FromResult(Current = Next);
    }
}

public class SkillCommandTests
{
    private sealed class NoSession : ISessionControl, ISessionCatalog, IUndoAction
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

    private sealed record Sut(SlashCommandRegistry Registry, TestConsole Console, FakeSkillCatalog? Catalog)
    {
        /// <summary>Runs one line the way the chat loop does: a fresh context per line.</summary>
        public async Task<SlashContext> RunAsync(string line)
        {
            var s = new NoSession();
            var ctx = new SlashContext(Console, T.Theme(Console), s, s, s, Registry);
            Assert.True(await Registry.TryExecuteAsync(line, ctx));
            return ctx;
        }
    }

    private static Sut Make(FakeSkillCatalog? catalog, bool interactive = true, int width = 100)
    {
        var registry = SlashCommandRegistry.CreateDefault();
        registry.Skills = catalog;
        return new Sut(registry, T.Console(interactive, width), catalog);
    }

    private static readonly SkillInfo Review = FakeSkillCatalog.User("review-pr", "Reviews a pull request");
    private static readonly SkillInfo Release = FakeSkillCatalog.Project("release-notes", "Writes release notes");

    private static string With(string name, string request) =>
        $"Use the skill \"{name}\" for the user's request below: first call load_skill with skillName \"{name}\", then follow its instructions. " +
        $"Everything after the next blank line is the user's request, verbatim.\n\n{request}";

    private static string Without(string name) =>
        $"Use the skill \"{name}\": first call load_skill with skillName \"{name}\", then follow its instructions. " +
        "The user gave no further request: apply the skill to the current conversation and task.";

    // ---- the raw rest of the line ----

    [Theory]
    [InlineData("/skill review-pr fix \"the  thing\"   now", "review-pr fix \"the  thing\"   now")]
    [InlineData("/review-pr   two   spaces", "two   spaces")]
    [InlineData("/review-pr 'single' and \"double\" and un\"balanced", "'single' and \"double\" and un\"balanced")]
    [InlineData("/review-pr zażółć gęślą jaźń 日本語 🙂", "zażółć gęślą jaźń 日本語 🙂")]
    [InlineData("/review-pr look at src/a/b.cs and /etc/hosts", "look at src/a/b.cs and /etc/hosts")]
    [InlineData("/review-pr --force -v", "--force -v")]
    [InlineData("/review-pr\tafter a tab", "after a tab")]
    [InlineData("/review-pr first line\n  second line", "first line\n  second line")]
    [InlineData("  /Review-PR   padded   ", "padded")]
    [InlineData("/review-pr", "")]
    public void Parser_keeps_the_text_after_the_name_as_typed(string line, string raw)
    {
        var parsed = SlashCommandParser.Parse(line)!;

        Assert.Equal(raw, parsed.RawArgs);
        Assert.Equal(line.Trim()[1..].Split([' ', '\t'], 2)[0].ToLowerInvariant(), parsed.Name);
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("name", "name", "")]
    [InlineData("  name   rest  of \"it\" ", "name", "rest  of \"it\" ")]
    [InlineData("name\nrest", "name", "rest")]
    public void Split_first_separates_one_word_and_leaves_the_rest_alone(string text, string first, string rest) =>
        Assert.Equal((first, rest), SlashCommandParser.SplitFirst(text));

    // ---- /skills ----

    [Fact]
    public async Task Skills_lists_name_origin_and_description_and_says_how_to_run_one()
    {
        var sut = Make(new FakeSkillCatalog(Release, Review));

        var ctx = await sut.RunAsync("/skills");

        var lines = sut.Console.Lines;
        Assert.Equal("Skills (2)", lines[0]);
        Assert.Equal("  release-notes  project  Writes release notes", lines[1].TrimEnd());
        Assert.Equal("  review-pr      user     Reviews a pull request", lines[2].TrimEnd());
        Assert.Equal("Run one with /<name> [request] or /skill <name> [request].", lines[3]);
        Assert.Contains($"Skills live in {FakeSkillCatalog.UserDir} (user) and {FakeSkillCatalog.ProjectDir} (project, loaded after a one-time trust prompt).", Flat(sut));
        Assert.Contains("needs a restart", Flat(sut));
        Assert.DoesNotContain("not trusted", sut.Console.Output);
        Assert.Null(ctx.PromptToRun);
        Assert.Equal(1, sut.Catalog!.Refreshes);
    }

    private static string Flat(Sut sut) => string.Join(' ', sut.Console.Lines.Select(l => l.Trim()));

    [Fact]
    public async Task Skills_reads_the_list_again_each_time()
    {
        var sut = Make(new FakeSkillCatalog());
        await sut.RunAsync("/skills");
        sut.Catalog!.Next = FakeSkillCatalog.Snapshot([Review]);

        await sut.RunAsync("/skills");

        Assert.Contains("No skills available.", sut.Console.Output);
        Assert.Contains("review-pr", sut.Console.Output);
    }

    [Fact]
    public async Task Skills_says_when_there_are_none_and_where_they_would_live()
    {
        var sut = Make(new FakeSkillCatalog());

        await sut.RunAsync("/skills");

        Assert.Equal("No skills available.", sut.Console.Lines[0]);
        Assert.DoesNotContain("Run one with", sut.Console.Output);
        Assert.Contains(FakeSkillCatalog.UserDir, sut.Console.Output);
        Assert.Contains(FakeSkillCatalog.ProjectDir, sut.Console.Output);
        Assert.Contains("SKILL.md", sut.Console.Output);
    }

    [Fact]
    public async Task Skills_says_that_project_skills_exist_but_were_declined()
    {
        var sut = Make(new FakeSkillCatalog(Review) { Next = FakeSkillCatalog.Snapshot([Review], ProjectSkillsStatus.Declined) });

        await sut.RunAsync("/skills");

        Assert.Contains("review-pr", sut.Console.Output);
        Assert.Contains($"Project skills in {FakeSkillCatalog.ProjectDir} were not loaded: the set is not trusted. Restart Ass to be asked again.", Flat(sut));
    }

    [Fact]
    public async Task Skills_says_that_project_skills_were_rejected_for_leaving_the_solution_directory()
    {
        var sut = Make(new FakeSkillCatalog { Next = FakeSkillCatalog.Snapshot([], ProjectSkillsStatus.RejectedOutsideRoot) });

        await sut.RunAsync("/skills");

        Assert.Contains("No skills available.", sut.Console.Output);
        Assert.Contains($"Project skills in {FakeSkillCatalog.ProjectDir} were rejected: the directory, or a link in it, leads outside the solution directory.", Flat(sut));
    }

    [Theory]
    [InlineData(ProjectSkillsStatus.Trusted)]
    [InlineData(ProjectSkillsStatus.TrustedByPrompt)]
    [InlineData(ProjectSkillsStatus.NoProjectSkills)]
    public async Task Skills_has_no_trust_note_when_nothing_was_held_back(ProjectSkillsStatus status)
    {
        var sut = Make(new FakeSkillCatalog { Next = FakeSkillCatalog.Snapshot([Release], status) });

        await sut.RunAsync("/skills");

        Assert.DoesNotContain("Project skills in", sut.Console.Output);
    }

    [Fact]
    public async Task Skills_reports_a_directory_that_could_not_be_read()
    {
        var sut = Make(new FakeSkillCatalog { Next = FakeSkillCatalog.Snapshot([Review], problem: "Skills in /w/.ass/skills could not be read (IOException).") });

        await sut.RunAsync("/skills");

        Assert.Contains("Skills in /w/.ass/skills could not be read (IOException).", sut.Console.Output);
    }

    [Fact]
    public async Task Skills_cuts_a_long_or_multi_line_description_to_one_line_of_the_terminal_width()
    {
        var wordy = FakeSkillCatalog.User("wordy", "First line\n   second line " + new string('x', 300));
        var sut = Make(new FakeSkillCatalog(wordy), width: 60);

        await sut.RunAsync("/skills");

        var line = sut.Console.Lines[1];
        Assert.StartsWith("  wordy  user     First line second line xxx", line);
        Assert.Equal(59, line.Length);
        Assert.EndsWith("…", line);
    }

    [Fact]
    public async Task Skills_marks_a_skill_hidden_by_a_command_of_the_same_name()
    {
        var sut = Make(new FakeSkillCatalog(FakeSkillCatalog.User("commit", "Commit conventions"), Review));

        await sut.RunAsync("/skills");

        Assert.Equal("  commit     user     [run with /skill commit] Commit conventions", sut.Console.Lines[1].TrimEnd());
        Assert.DoesNotContain("[run with", sut.Console.Lines[2]);
    }

    [Fact]
    public async Task Skills_works_the_same_on_a_non_interactive_console_and_asks_nothing()
    {
        var sut = Make(new FakeSkillCatalog(Review), interactive: false);

        await sut.RunAsync("/skills");
        var ctx = await sut.RunAsync("/skill review-pr go");

        Assert.Contains("review-pr  user     Reviews a pull request", sut.Console.Output);
        Assert.Equal(With("review-pr", "go"), ctx.PromptToRun);
    }

    [Theory]
    [InlineData("/skills")]
    [InlineData("/skill x")]
    public async Task Without_a_catalog_the_commands_say_so(string line)
    {
        var sut = Make(null);

        var ctx = await sut.RunAsync(line);

        Assert.Contains("Skills are not available.", sut.Console.Output);
        Assert.Null(ctx.PromptToRun);
    }

    // ---- /skill <name> [request] ----

    [Fact]
    public async Task Skill_hands_the_loop_a_prompt_with_the_canonical_name_and_the_request_as_typed()
    {
        var sut = Make(new FakeSkillCatalog(Review));

        var ctx = await sut.RunAsync("/skill Review-PR   check \"a  b\"  --strict /x/y  ");

        Assert.Equal(With("review-pr", "check \"a  b\"  --strict /x/y"), ctx.PromptToRun);
        Assert.Contains("Running skill review-pr (user).", sut.Console.Output);
        Assert.False(ctx.ExitRequested);
    }

    [Fact]
    public async Task Skill_without_a_request_applies_the_skill_to_the_current_task()
    {
        var sut = Make(new FakeSkillCatalog(Release));

        var ctx = await sut.RunAsync("/skill release-notes");

        Assert.Equal(Without("release-notes"), ctx.PromptToRun);
        Assert.Contains("Running skill release-notes (project).", sut.Console.Output);
    }

    [Fact]
    public async Task Skill_without_a_name_shows_the_usage_and_runs_nothing()
    {
        var sut = Make(new FakeSkillCatalog(Review));

        var ctx = await sut.RunAsync("/skill   ");

        Assert.Contains("Usage: /skill <name> [request]. /skills lists them.", sut.Console.Output);
        Assert.Null(ctx.PromptToRun);
    }

    [Theory]
    [InlineData("/skill nope do it", "nope")]
    [InlineData("/skill review do it", "review")]                 // a prefix is not a match
    [InlineData("/skill \"review-pr\" do it", "\"review-pr\"")]    // the name is taken literally, quotes included
    [InlineData("/skill ../review-pr x", "../review-pr")]
    public async Task Skill_with_an_unknown_name_says_so_and_runs_nothing(string line, string shown)
    {
        var sut = Make(new FakeSkillCatalog(Review));

        var ctx = await sut.RunAsync(line);

        Assert.Contains($"Unknown skill '{shown}'. /skills lists the available ones.", sut.Console.Output);
        Assert.Null(ctx.PromptToRun);
    }

    [Fact]
    public async Task Skill_with_an_unknown_name_mentions_declined_project_skills()
    {
        var sut = Make(new FakeSkillCatalog { Next = FakeSkillCatalog.Snapshot([], ProjectSkillsStatus.Declined) });

        await sut.RunAsync("/skill release-notes");

        Assert.Contains("Unknown skill 'release-notes'.", sut.Console.Output);
        Assert.Contains("were not loaded: the set is not trusted", Flat(sut));
    }

    [Fact]
    public async Task Skill_finds_a_skill_that_appeared_after_the_last_list_was_read()
    {
        var sut = Make(new FakeSkillCatalog());
        sut.Catalog!.Next = FakeSkillCatalog.Snapshot([Review]);

        var ctx = await sut.RunAsync("/skill review-pr");

        Assert.Equal(Without("review-pr"), ctx.PromptToRun);
    }

    [Fact]
    public async Task Skill_runs_a_skill_whose_name_is_also_a_command_and_the_bare_name_stays_the_command()
    {
        var sut = Make(new FakeSkillCatalog(FakeSkillCatalog.User("help", "Helps"), FakeSkillCatalog.User("skill", "Meta")));

        var viaSkill = await sut.RunAsync("/skill help me out");
        var meta = await sut.RunAsync("/skill skill");
        var bare = await sut.RunAsync("/help me out");

        Assert.Equal(With("help", "me out"), viaSkill.PromptToRun);
        Assert.Equal(Without("skill"), meta.PromptToRun);
        Assert.Null(bare.PromptToRun);
        Assert.Contains("List available commands", sut.Console.Output);   // /help ran
    }

    [Fact]
    public async Task A_cancelled_lookup_is_reported_and_runs_nothing()
    {
        var sut = Make(new FakeSkillCatalog(Review) { CancelRefresh = true });

        var viaSkill = await sut.RunAsync("/skill review-pr");
        var shortForm = await sut.RunAsync("/review-pr");

        Assert.Null(viaSkill.PromptToRun);
        Assert.Null(shortForm.PromptToRun);
        Assert.Equal(2, sut.Console.Output.Split("Cancelled.").Length - 1);
    }

    // ---- /<name> [request] ----

    [Theory]
    [InlineData("/review-pr check \"a  b\"", "check \"a  b\"")]
    [InlineData("/REVIEW-PR check", "check")]
    [InlineData("/Review-Pr   -n 3 /tmp/x", "-n 3 /tmp/x")]
    public async Task Short_form_runs_the_skill_under_its_canonical_name(string line, string request)
    {
        var sut = Make(new FakeSkillCatalog(Review));

        var ctx = await sut.RunAsync(line);

        Assert.Equal(With("review-pr", request), ctx.PromptToRun);
        Assert.Contains("Running skill review-pr (user).", sut.Console.Output);
    }

    [Fact]
    public async Task Short_form_without_a_request_applies_the_skill_to_the_current_task()
    {
        var sut = Make(new FakeSkillCatalog(Review));

        Assert.Equal(Without("review-pr"), (await sut.RunAsync("/review-pr")).PromptToRun);
    }

    [Theory]
    [InlineData("/commit msg")]
    [InlineData("/mode execute")]
    [InlineData("/skills")]
    [InlineData("/exit")]
    public async Task Commands_win_over_skills_of_the_same_name(string line)
    {
        var names = new[] { "commit", "mode", "skills", "exit" };
        var sut = Make(new FakeSkillCatalog([.. names.Select(n => FakeSkillCatalog.User(n))]));

        var ctx = await sut.RunAsync(line);

        Assert.Null(ctx.PromptToRun);
        Assert.DoesNotContain("Running skill", sut.Console.Output);
        Assert.Equal(line == "/skills" ? 1 : 0, sut.Catalog!.Refreshes);   // only /skills itself looked at the catalog
    }

    [Fact]
    public async Task Short_form_finds_a_skill_that_appeared_after_the_last_list_was_read()
    {
        var sut = Make(new FakeSkillCatalog());
        sut.Catalog!.Next = FakeSkillCatalog.Snapshot([Review]);

        Assert.Equal(Without("review-pr"), (await sut.RunAsync("/review-pr")).PromptToRun);
    }

    [Fact]
    public async Task Unknown_name_keeps_the_message_and_suggests_a_close_command_or_skill()
    {
        var sut = Make(new FakeSkillCatalog(Review));

        var far = await sut.RunAsync("/zzzzzzzz");
        var nearCommand = await sut.RunAsync("/hlep");
        var nearSkill = await sut.RunAsync("/reveiw-pr x");

        Assert.Contains("Unknown command /zzzzzzzz. Type /help for a list.", sut.Console.Output);
        Assert.Contains("Unknown command /hlep. Did you mean /help?", sut.Console.Output);
        Assert.Contains("Unknown command /reveiw-pr. Did you mean /review-pr?", sut.Console.Output);
        Assert.All(new[] { far, nearCommand, nearSkill }, c => Assert.Null(c.PromptToRun));
    }

    [Fact]
    public async Task Without_a_catalog_an_unknown_name_is_just_unknown()
    {
        var sut = Make(null);

        var ctx = await sut.RunAsync("/review-pr x");

        Assert.Contains("Unknown command /review-pr.", sut.Console.Output);
        Assert.Null(ctx.PromptToRun);
    }

    [Fact]
    public async Task Path_like_input_is_still_no_command_even_when_a_skill_has_that_first_word()
    {
        var sut = Make(new FakeSkillCatalog(FakeSkillCatalog.User("usr")));
        var s = new NoSession();
        var ctx = new SlashContext(sut.Console, T.Theme(sut.Console), s, s, s, sut.Registry);

        Assert.False(await sut.Registry.TryExecuteAsync("/usr/bin/x", ctx));
        Assert.Null(ctx.PromptToRun);
    }

    // ---- help and completion ----

    [Fact]
    public async Task Help_lists_both_commands()
    {
        var sut = Make(new FakeSkillCatalog());

        await sut.RunAsync("/help");

        Assert.Contains("/skills", sut.Console.Output);
        Assert.Contains("/skill <name> [request]", sut.Console.Output);
    }

    [Fact]
    public void Completion_offers_skills_after_the_commands_marked_as_skills_with_their_description()
    {
        var registry = Make(new FakeSkillCatalog(Review, Release, FakeSkillCatalog.User("refactor", "Line one\nline two"))).Registry;

        var items = registry.Complete("/re");

        Assert.Equal(["/resume ", "/refactor ", "/release-notes ", "/review-pr "], items.Select(i => i.Value));
        Assert.DoesNotContain("skill", items[0].Hint);
        Assert.Equal("skill: Line one line two", items[1].Hint);
        Assert.Equal("skill: Writes release notes", items[2].Hint);
        Assert.Equal("skill: Reviews a pull request", items[3].Hint);
    }

    [Fact]
    public void Completion_of_a_bare_slash_lists_every_command_and_then_every_skill()
    {
        var registry = Make(new FakeSkillCatalog(Review, Release)).Registry;

        var values = registry.Complete("/").Select(i => i.Value).ToList();

        var commands = registry.Commands.Select(c => "/" + c.Name + " ").ToList();
        Assert.Equal([.. commands, "/release-notes ", "/review-pr "], values);
        Assert.Contains("/skill ", values);
        Assert.Contains("/skills ", values);
    }

    [Fact]
    public void Completion_does_not_offer_the_short_form_of_a_skill_hidden_by_a_command()
    {
        var registry = Make(new FakeSkillCatalog(FakeSkillCatalog.User("commit", "Commit conventions"), FakeSkillCatalog.User("compare"))).Registry;

        var items = registry.Complete("/com");

        Assert.Equal(["/commit ", "/compact ", "/compare "], items.Select(i => i.Value));
        Assert.DoesNotContain("Commit conventions", items[0].Hint);   // that is the command
    }

    [Fact]
    public void Completion_is_case_insensitive_for_skills_too()
    {
        var registry = Make(new FakeSkillCatalog(Review)).Registry;

        Assert.Equal(["/review-pr "], registry.Complete("/REV").Select(i => i.Value));
    }

    [Theory]
    [InlineData("/skill ", new[] { "/skill commit ", "/skill release-notes ", "/skill review-pr " })]
    [InlineData("/skill re", new[] { "/skill release-notes ", "/skill review-pr " })]
    [InlineData("/SKILL   REV", new[] { "/skill review-pr " })]
    [InlineData("/skill c", new[] { "/skill commit " })]            // also a skill a command hides: /skill reaches it
    [InlineData("/skill x", new string[0])]
    [InlineData("/skill review-pr ", new string[0])]                // the name is complete, the request is free text
    [InlineData("/skill review-pr fix", new string[0])]
    [InlineData("/skills ", new string[0])]
    [InlineData("/mode ", new string[0])]
    [InlineData("/review-pr ", new string[0])]
    public void Completion_of_the_first_argument_of_skill_offers_skill_names(string text, string[] expected)
    {
        var registry = Make(new FakeSkillCatalog(FakeSkillCatalog.User("commit", "Commit conventions"), Release, Review)).Registry;

        var items = registry.Complete(text);

        Assert.Equal(expected, items.Select(i => i.Value));
        if (text == "/skill c") Assert.Equal("Commit conventions", items[0].Hint);
    }

    [Fact]
    public void Completion_uses_the_last_list_read_and_never_reads_files()
    {
        var catalog = new FakeSkillCatalog();
        catalog.Next = FakeSkillCatalog.Snapshot([Review]);
        var registry = Make(catalog).Registry;

        Assert.DoesNotContain(registry.Complete("/"), i => i.Value == "/review-pr ");
        Assert.Empty(registry.Complete("/skill "));
        Assert.Equal(0, catalog.Refreshes);
    }

    [Fact]
    public void Completion_without_a_catalog_is_commands_only()
    {
        var registry = Make(null).Registry;

        Assert.Equal(["/skill ", "/skills "], registry.Complete("/sk").Select(i => i.Value));
        Assert.Empty(registry.Complete("/skill "));
        Assert.Empty(registry.Complete("plain"));
        Assert.Empty(registry.Complete(""));
    }

    [Fact]
    public void The_menu_below_the_input_line_shows_skills_with_their_mark()
    {
        var registry = Make(new FakeSkillCatalog(Review, Release)).Registry;
        var keys = new ScriptedKeys("/re", ConsoleKey.Enter);
        var screen = new StringWriter();
        var editor = new LineEditor(keys, screen, width: () => 100) { Completer = registry.Complete };

        editor.ReadLine("> ");

        var drawn = screen.ToString();
        Assert.Contains("/resume", drawn);
        Assert.Contains("/release-notes  skill: Writes release notes", drawn);
        Assert.Contains("/review-pr      skill: Reviews a pull request", drawn);
    }

    private sealed class ScriptedKeys(string text, ConsoleKey last) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new([.. text.Select(c => new ConsoleKeyInfo(c, ConsoleKey.None, false, false, false)), new ConsoleKeyInfo('\r', last, false, false, false)]);
        public ConsoleKeyInfo ReadKey() => _keys.Dequeue();
    }
}
