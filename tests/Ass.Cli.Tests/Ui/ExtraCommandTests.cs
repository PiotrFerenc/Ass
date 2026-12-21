using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

public class ExtraCommandTests
{
    private sealed class NoSession : ISessionControl, ISessionCatalog, IUndoAction, ISessionStateSink
    {
        public AgentMode Mode { get; private set; } = AgentMode.Plan;
        public string Model => "m";
        public IReadOnlyList<TodoItem> Todos => [];
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) => Task.CompletedTask;
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("c");
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "u"));
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
        public void ModeChanged(AgentMode mode) => Mode = mode;
    }

    private sealed class GitFake : IGitOperations
    {
        public Result<GitStatus> Status { get; set; } = Result<GitStatus>.Ok(new GitStatus("main", [new GitStatusEntry("a.cs", "M"), new GitStatusEntry("b.txt", "??")]));
        public string Unstaged { get; set; } = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1,2 +1,3 @@\n x\n-old\n+new\n+more\n";
        public string Staged { get; set; } = "";
        public List<string> Commits { get; } = [];
        public Result<string> CommitResult { get; set; } = Result<string>.Ok("abc1234 msg");
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => Task.FromResult(Status);
        public int DiffCalls { get; private set; }
        public Task<Result<string>> DiffAsync(bool staged, CancellationToken ct) { DiffCalls++; return Task.FromResult(Result<string>.Ok(staged ? Staged : Unstaged)); }
        public Task<Result<string>> CommitAsync(string message, CancellationToken ct) { Commits.Add(message); return Task.FromResult(CommitResult); }
    }

    private sealed class ReaderFake(string? reply) : ILineReader
    {
        public List<string> Prompts { get; } = [];
        public Task<string?> ReadAsync(string prompt, CancellationToken ct) { Prompts.Add(prompt); return Task.FromResult(reply); }
        public void SaveHistory() { }
    }

    private sealed class StoreFake : IProjectMemoryStore, IProjectMemory
    {
        public string MemoryFilePath => ".ass/MEMORY.md";
        public string? Text { get; set; }
        public List<string> Added { get; } = [];
        public bool Ensured { get; private set; }
        public string AbsPath { get; set; } = "/ws/.ass/MEMORY.md";
        public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult(Text);
        public Task<IReadOnlyList<string>> ListSourcesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["ASS.md", ".ass/rules/r.md"]);
        public Task<Result<string>> EnsureFileAsync(CancellationToken ct) { Ensured = true; return Task.FromResult(Result<string>.Ok(AbsPath)); }
        public Task<Result> AppendAsync(string text, CancellationToken ct) { Added.Add(text); return Task.FromResult(Result.Ok()); }
    }

    private sealed class EditorFake(bool available) : IEditorLauncher
    {
        public string? Opened { get; private set; }
        public Task<bool> OpenAsync(string path, CancellationToken ct) { Opened = path; return Task.FromResult(available); }
    }

    private static (SlashContext Ctx, TestConsole C, SlashCommandRegistry R) Make(SlashServices services, bool interactive = true)
    {
        var c = T.Console(interactive);
        var s = new NoSession();
        var r = SlashCommandRegistry.CreateDefault();
        return (new SlashContext(c, T.Theme(c), s, s, s, r, default, services), c, r);
    }

    // ---- SessionUsage ----

    [Fact]
    public void Usage_accumulates_and_formats_compactly()
    {
        var u = new SessionUsage();
        u.Add(12_000, 3_100);
        u.Add(400, null);
        Assert.Equal((12_400L, 3_100L, 15_500L, 2), (u.InputTokens, u.OutputTokens, u.TotalTokens, u.Turns));
        Assert.Equal("12.4k/3.1k tok", u.FormatCompact());
        Assert.Null(u.Cost);
        Assert.Equal("1.5M", SessionUsage.Compact(1_500_000));
        Assert.Equal("999", SessionUsage.Compact(999));
    }

    [Fact]
    public void Usage_cost_needs_both_prices()
    {
        var u = new SessionUsage();
        u.Add(1_000_000, 500_000);
        u.Configure(new AssSettings { InputPricePerMillionTokens = 3m });
        Assert.Null(u.Cost);
        u.Configure(new AssSettings { InputPricePerMillionTokens = 3m, OutputPricePerMillionTokens = 15m });
        Assert.Equal(10.5m, u.Cost);
        Assert.EndsWith("· $10.50", u.FormatCompact());
        Assert.Equal("$0.0003", SessionUsage.FormatCost(0.0003m));
    }

    [Fact]
    public void Cached_input_is_priced_separately_only_when_its_price_is_set()
    {
        var u = new SessionUsage();
        u.Add(1_000_000, 500_000, cachedInput: 800_000, modelCalls: 4);
        Assert.Equal((800_000L, 80, 4), (u.CachedInputTokens, u.CachedInputPercent, u.ModelCalls));
        u.Configure(new AssSettings { InputPricePerMillionTokens = 3m, OutputPricePerMillionTokens = 15m });
        Assert.Equal(10.5m, u.Cost);                       // no cached price: the formula is what it was
        u.Configure(new AssSettings { InputPricePerMillionTokens = 3m, OutputPricePerMillionTokens = 15m, CachedInputPricePerMillionTokens = 0.3m });
        Assert.Equal(0.2m * 3m + 0.8m * 0.3m + 7.5m, u.Cost);   // cached tokens are part of the input count: 200k full price + 800k cached price
        u.Configure(new AssSettings { InputPricePerMillionTokens = 3m, CachedInputPricePerMillionTokens = 0.3m });
        Assert.Null(u.Cost);                               // still needs both base prices

        var odd = new SessionUsage();
        odd.Configure(new AssSettings { InputPricePerMillionTokens = 1m, OutputPricePerMillionTokens = 1m, CachedInputPricePerMillionTokens = 0m });
        odd.Add(100, 0, cachedInput: 500, modelCalls: 1);  // an endpoint reporting more cached than input never produces a negative cost
        Assert.Equal((100L, 100, 0m), (odd.CachedInputTokens, odd.CachedInputPercent, odd.Cost!.Value));
        odd.Reset();
        Assert.Equal((0L, 0), (odd.CachedInputTokens, odd.ModelCalls));
    }

    [Fact]
    public void No_cache_verdict_needs_a_few_model_calls()
    {
        var u = new SessionUsage();
        Assert.False(u.NoCacheReported);
        u.Add(1000, 10, cachedInput: 0, modelCalls: SessionUsage.MinCallsForCacheVerdict - 1);
        Assert.False(u.NoCacheReported);                   // too early to tell
        u.Add(1000, 10, cachedInput: null, modelCalls: 1);
        Assert.True(u.NoCacheReported);
        u.Add(1000, 10, cachedInput: 1, modelCalls: 1);
        Assert.False(u.NoCacheReported);
    }

    [Fact]
    public void Usage_budget_block_and_resets()
    {
        var u = new SessionUsage();
        u.Configure(new AssSettings { SessionTokenBudget = 100 });
        u.Add(60, 40);
        Assert.False(u.OverBudget);
        u.Add(1, 0);
        Assert.True(u.OverBudget);
        u.Block();
        Assert.True(u.Blocked);
        u.ResetBudget();
        Assert.False(u.Blocked);
        Assert.False(u.OverBudget);
        Assert.Equal(0, u.BudgetUsed);
        Assert.Equal(101, u.TotalTokens);
        u.Add(200, 0);
        u.Block();
        u.Reset();
        Assert.Equal((0L, false, 0), (u.TotalTokens, u.Blocked, u.Turns));
    }

    [Fact]
    public void Usage_zero_budget_means_unset()
    {
        var u = new SessionUsage();
        u.Configure(new AssSettings { SessionTokenBudget = 0 });
        u.Add(10, 10);
        Assert.Null(u.Budget);
        Assert.False(u.OverBudget);
    }

    [Fact]
    public void Renderer_feeds_usage_from_turn_completed()
    {
        var c = T.Console();
        var u = new SessionUsage();
        var sut = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), new Sink(), new WorkspaceInvalidator(new FakeWorkspace()), null, u);
        sut.BeginTurn();
        sut.Render(new TurnCompleted(false, 100, 20));
        sut.Render(new TurnCompleted(false, 5, null));
        sut.Render(new TurnCompleted(false, null, null));
        Assert.Equal((105L, 20L, 2), (u.InputTokens, u.OutputTokens, u.Turns));
        sut.Render(new TurnCompleted(false, 1000, 50, LastInputTokens: 200, SubAgentTokens: 800, CachedInputTokens: 600, ModelCalls: 5));
        Assert.Equal((1105L, 70L, 800L, 600L, 5), (u.InputTokens, u.OutputTokens, u.SubAgentTokens, u.CachedInputTokens, u.ModelCalls));
        Assert.Contains("1000 in (600 cached) · 50 out tokens", c.Output);
        Assert.Contains("100 in · 20 out tokens", c.Output);
    }

    private sealed class Sink : ISessionStateSink
    {
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
        public void ModeChanged(AgentMode mode) { }
    }

    // ---- status bar ----

    [Fact]
    public void Status_bar_shows_usage_segment()
    {
        var o = new StringWriter();
        var bar = new StatusBar(o, new Theme(false, true), true, () => 30, () => 100);
        bar.Enable();
        o.GetStringBuilder().Clear();
        bar.Render("m", AgentMode.Plan, "/w/Shop", "12.4k/3.1k tok · $0.12");
        Assert.Contains("12.4k/3.1k tok · $0.12", o.ToString());
        Assert.Contains("Shop", o.ToString());
    }

    // ---- key prompt ----

    [Theory]
    [InlineData('y', true)]
    [InlineData('Y', true)]
    [InlineData('n', false)]
    public async Task Key_prompt_answers(char key, bool expected)
    {
        var c = T.Console(interactive: true);
        c.Input.PushCharacter(key);
        Assert.Equal(expected, await KeyPrompt.ConfirmAsync(c, T.Theme(c), "Sure?", default));
    }

    [Fact]
    public async Task Key_prompt_ignores_other_keys_and_Enter_does_not_confirm()
    {
        var c = T.Console(interactive: true);
        c.Input.PushKey(ConsoleKey.Enter);
        c.Input.PushCharacter('x');
        c.Input.PushCharacter('y');
        Assert.True(await KeyPrompt.ConfirmAsync(c, T.Theme(c), "Sure?", default));
    }

    [Fact]
    public async Task Key_prompt_is_no_when_not_interactive()
    {
        var c = T.Console(interactive: false);
        Assert.False(await KeyPrompt.ConfirmAsync(c, T.Theme(c), "Sure?", default));
    }

    // ---- /usage /budget ----

    [Fact]
    public async Task Usage_command_prints_totals_cost_and_budget()
    {
        var u = new SessionUsage();
        u.Configure(new AssSettings { InputPricePerMillionTokens = 1m, OutputPricePerMillionTokens = 2m, SessionTokenBudget = 5000 });
        u.Add(1000, 500);
        var (ctx, c, r) = Make(new SlashServices { Usage = u });
        await r.TryExecuteAsync("/usage", ctx);
        Assert.Contains("1,000 in", c.Output);
        Assert.Contains("500 out", c.Output);
        Assert.Contains("Cost: $0.00", c.Output);
        Assert.Contains("1,500 / 5,000", c.Output);
        Assert.DoesNotContain("sub-agent", c.Output);
        Assert.DoesNotContain("Cached input", c.Output);   // one turn without call counts: nothing to say yet
    }

    [Fact]
    public async Task Usage_command_shows_cached_input_as_count_and_share()
    {
        var u = new SessionUsage();
        u.Add(10_000, 500, cachedInput: 7_500, modelCalls: 6);
        var (ctx, c, r) = Make(new SlashServices { Usage = u });
        await r.TryExecuteAsync("/usage", ctx);
        Assert.Contains("Cached input: 7,500 tokens (75% of input)", c.Output);
        Assert.DoesNotContain("probably not active", c.Output);
    }

    [Fact]
    public async Task Usage_command_says_so_when_the_endpoint_never_reports_cached_tokens()
    {
        var u = new SessionUsage();
        u.Add(10_000, 500, cachedInput: 0, modelCalls: 2);
        var (ctx, c, r) = Make(new SlashServices { Usage = u });
        await r.TryExecuteAsync("/usage", ctx);
        Assert.DoesNotContain("Cached input", c.Output);
        u.Add(10_000, 500, cachedInput: 0, modelCalls: 2);
        await r.TryExecuteAsync("/usage", ctx);
        Assert.Contains("Cached input: 0 after 4 model calls.", c.Output.ReplaceLineEndings(" "));
        Assert.Contains("prompt caching is probably not active", c.Output.ReplaceLineEndings(" "));
    }

    [Fact]
    public async Task Usage_command_says_how_much_the_explore_sub_agent_spent()
    {
        var u = new SessionUsage();
        u.Add(5000, 500, lastCallInput: 900, subAgent: 4200);
        var (ctx, c, r) = Make(new SlashServices { Usage = u });
        await r.TryExecuteAsync("/usage", ctx);
        Assert.Contains("5,000 in", c.Output);
        Assert.Contains("of which the explore sub-agent: 4,200 tokens", c.Output);
    }

    [Fact]
    public async Task Usage_command_hints_when_prices_are_missing()
    {
        var (ctx, c, r) = Make(new SlashServices { Usage = new SessionUsage() });
        await r.TryExecuteAsync("/usage", ctx);
        Assert.Contains("InputPricePerMillionTokens", c.Output);
    }

    [Fact]
    public async Task Budget_reset_lifts_the_block()
    {
        var u = new SessionUsage();
        u.Configure(new AssSettings { SessionTokenBudget = 10 });
        u.Add(20, 0);
        u.Block();
        var (ctx, c, r) = Make(new SlashServices { Usage = u });
        await r.TryExecuteAsync("/budget", ctx);
        Assert.Contains("blocked", c.Output);
        await r.TryExecuteAsync("/budget reset", ctx);
        Assert.False(u.Blocked);
        Assert.Contains("Budget reset", c.Output);
    }

    // ---- /diff ----

    [Fact]
    public async Task Diff_renders_working_tree_diff()
    {
        var (ctx, c, r) = Make(new SlashServices { Git = new GitFake() });
        await r.TryExecuteAsync("/diff", ctx);
        Assert.Contains("new", c.Output);
        Assert.Contains("old", c.Output);
    }

    [Fact]
    public async Task Diff_without_changes_says_so()
    {
        var (ctx, c, r) = Make(new SlashServices { Git = new GitFake { Unstaged = "" } });
        await r.TryExecuteAsync("/diff", ctx);
        Assert.Contains("No changes", c.Output);
    }

    [Fact]
    public void Diff_stat_counts_per_file()
    {
        var stat = DiffStat.Compute("diff --git a/a b/a\n--- a/a\n+++ b/a\n@@ -1 +1,2 @@\n-x\n+y\n+z\ndiff --git a/b b/b\n--- a/b\n+++ b/b\n@@ -1 +0,0 @@\n-gone\n");
        Assert.Equal([new DiffStatEntry("a", 2, 1), new DiffStatEntry("b", 0, 1)], stat);
    }

    // ---- /commit ----

    [Fact]
    public async Task Commit_with_message_shows_summary_and_commits_only_after_y()
    {
        var git = new GitFake();
        var (ctx, c, r) = Make(new SlashServices { Git = git });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit fix the thing", ctx);
        Assert.Equal(["fix the thing"], git.Commits);
        Assert.Contains("On main: 2 changed file(s)", c.Output);
        Assert.Contains("a.cs  +2 -1", c.Output);
        Assert.Contains("Committed: abc1234 msg", c.Output);
    }

    [Fact]
    public async Task Commit_declined_does_not_commit()
    {
        var git = new GitFake();
        var (ctx, c, r) = Make(new SlashServices { Git = git });
        c.Input.PushCharacter('n');
        await r.TryExecuteAsync("/commit msg", ctx);
        Assert.Empty(git.Commits);
        Assert.Contains("Not committed", c.Output);
    }

    [Fact]
    public async Task Commit_never_happens_on_a_non_interactive_console()
    {
        var git = new GitFake();
        var (ctx, _, r) = Make(new SlashServices { Git = git }, interactive: false);
        await r.TryExecuteAsync("/commit msg", ctx);
        Assert.Empty(git.Commits);
    }

    [Fact]
    public async Task Commit_without_message_prompts_via_line_reader()
    {
        var git = new GitFake();
        var reader = new ReaderFake("typed message");
        var (ctx, c, r) = Make(new SlashServices { Git = git, Input = reader });
        c.Input.PushCharacter('e');   // write my own instead of the suggestion
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Equal(["message: "], reader.Prompts);
        Assert.Equal(["typed message"], git.Commits);
        Assert.Contains("Not in Conventional Commits form", c.Output);
    }

    [Fact]
    public async Task Commit_with_blank_message_aborts_and_clean_tree_is_reported()
    {
        var git = new GitFake();
        var (ctx, c, r) = Make(new SlashServices { Git = git, Input = new ReaderFake("  ") });
        c.Input.PushCharacter('e');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Empty(git.Commits);
        Assert.Contains("Empty message", c.Output);

        git.Status = Result<GitStatus>.Ok(new GitStatus("main", []));
        await r.TryExecuteAsync("/commit x", ctx);
        Assert.Contains("Nothing to commit", c.Output);
    }

    [Fact]
    public async Task Commit_failure_is_reported()
    {
        var git = new GitFake { CommitResult = Result<string>.Fail("git.failed", "hook rejected") };
        var (ctx, c, r) = Make(new SlashServices { Git = git });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit m", ctx);
        Assert.Contains("hook rejected", c.Output);
    }

    [Fact]
    public async Task Commit_shows_the_diff_and_proposes_a_conventional_message()
    {
        var git = new GitFake { Status = Result<GitStatus>.Ok(new GitStatus("main", [new GitStatusEntry("src/Ass.Cli/Ui/Foo.cs", "M")])) };
        var (ctx, c, r) = Make(new SlashServices { Git = git });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Contains("+new", c.Output);                              // the diff is rendered
        Assert.Contains("Suggested message", c.Output);
        Assert.Equal(["chore(cli): update Foo.cs"], git.Commits);        // y commits the suggestion
        Assert.DoesNotContain("Not in Conventional Commits", c.Output);
    }

    [Fact]
    public async Task Commit_cancelled_at_the_suggestion_does_not_commit()
    {
        var git = new GitFake();
        var (ctx, c, r) = Make(new SlashServices { Git = git });
        c.Input.PushCharacter('n');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Empty(git.Commits);
        Assert.Contains("Not committed", c.Output);
    }

    /// <summary>A git that answers the combined diff itself, as the real adapter does.</summary>
    private sealed class OneDiffGit(string diff) : IGitOperations
    {
        public int AllCalls { get; private set; }
        public int SeparateCalls { get; private set; }
        public List<string> Commits { get; } = [];
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => Task.FromResult(Result<GitStatus>.Ok(new GitStatus("main", [new GitStatusEntry("a.cs", "MM")])));
        public Task<Result<string>> DiffAsync(bool staged, CancellationToken ct) { SeparateCalls++; return Task.FromResult(Result<string>.Ok("")); }
        public Task<Result<string>> DiffAllAsync(CancellationToken ct) { AllCalls++; return Task.FromResult(Result<string>.Ok(diff)); }
        public Task<Result<string>> CommitAsync(string message, CancellationToken ct) { Commits.Add(message); return Task.FromResult(Result<string>.Ok("abc1234 msg")); }
    }

    [Fact]
    public async Task Commit_asks_git_for_one_combined_diff_and_uses_it_for_the_stat_the_view_and_the_message()
    {
        const string diff = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1,2 +1,3 @@\n x\n-old\n+fresh\n+more\n";
        var git = new OneDiffGit(diff);
        var gen = new GeneratorFake("fix(cli): one diff");
        var (ctx, c, r) = Make(new SlashServices { Git = git, CommitMessages = gen });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Equal(1, git.AllCalls);
        Assert.Equal(0, git.SeparateCalls);
        Assert.Contains("a.cs  +2 -1", c.Output);
        Assert.Contains("+fresh", c.Output);
        Assert.Same(diff, gen.Diff);                                     // handed on as it came, not copied
        Assert.Equal(["fix(cli): one diff"], git.Commits);
    }

    [Fact]
    public async Task Commit_with_staged_and_unstaged_changes_shows_both()
    {
        var git = new GitFake { Staged = "diff --git a/s.cs b/s.cs\n--- a/s.cs\n+++ b/s.cs\n@@ -1 +1 @@\n-was\n+staged\n" };
        var (ctx, c, r) = Make(new SlashServices { Git = git });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit both", ctx);
        Assert.Contains("a.cs  +2 -1", c.Output);
        Assert.Contains("s.cs  +1 -1", c.Output);
        Assert.Contains("+staged", c.Output);
        Assert.Contains("+new", c.Output);
    }

    private sealed class GeneratorFake(string? reply) : ICommitMessageGenerator
    {
        public string? Diff { get; private set; }
        public Task<string?> GenerateAsync(string diff, IReadOnlyList<GitStatusEntry> entries, CancellationToken ct) { Diff = diff; return Task.FromResult(reply); }
    }

    [Fact]
    public async Task Commit_uses_the_model_message_when_it_is_valid()
    {
        var git = new GitFake();
        var gen = new GeneratorFake("feat(cli): propose descriptive commit messages\n\n- the model reads the diff");
        var (ctx, c, r) = Make(new SlashServices { Git = git, CommitMessages = gen });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Equal(["feat(cli): propose descriptive commit messages\n\n- the model reads the diff"], git.Commits);
        Assert.Contains("+new", gen.Diff);                               // the generator received the diff
        Assert.Contains("- the model reads the diff", c.Output);          // the body is shown too
    }

    [Fact]
    public async Task Commit_falls_back_to_the_heuristic_when_the_model_gives_nothing()
    {
        var git = new GitFake { Status = Result<GitStatus>.Ok(new GitStatus("main", [new GitStatusEntry("src/Ass.Cli/Foo.cs", "M")])) };
        var (ctx, c, r) = Make(new SlashServices { Git = git, CommitMessages = new GeneratorFake(null) });
        c.Input.PushCharacter('y');
        await r.TryExecuteAsync("/commit", ctx);
        Assert.Equal(["chore(cli): update Foo.cs"], git.Commits);
        Assert.Contains("basic suggestion", c.Output);
    }

    [Theory]
    [InlineData("feat(cli): x\n\n- y", "feat(cli): x\n\n- y")]
    [InlineData("```\nfix: crash on empty input\n```", "fix: crash on empty input")]
    [InlineData("\"docs: update readme\"", "docs: update readme")]
    [InlineData("Here is your message: feat: x", null)]
    [InlineData("updated some files", null)]
    [InlineData("  ", null)]
    public void Model_reply_is_cleaned_or_rejected(string reply, string? expected) =>
        Assert.Equal(expected, ModelCommitMessageGenerator.Clean(reply));

    [Fact]
    public void Secret_files_are_never_part_of_the_prompt_and_the_diff_is_capped()
    {
        var diff = "diff --git a/src/Ass.Cli/appsettings.json b/src/Ass.Cli/appsettings.json\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+\"ApiKey\": \"sk-or-FAKE-SECRET\"\n"
                 + "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -1 +1 @@\n-old\n+new\n";
        var prompt = ModelCommitMessageGenerator.BuildPrompt(diff, [new GitStatusEntry("src/A.cs", "M")]);
        Assert.DoesNotContain("SECRET", prompt);
        Assert.DoesNotContain("sk-or", prompt);
        Assert.Contains("content omitted: appsettings.json", prompt);
        Assert.Contains("+new", prompt);

        var big = "diff --git a/b.cs b/b.cs\n" + string.Concat(Enumerable.Repeat("+line of code here\n", 3000));
        Assert.Contains("diff truncated", ModelCommitMessageGenerator.Sanitize(big));
        Assert.True(ModelCommitMessageGenerator.Sanitize(big).Length < ModelCommitMessageGenerator.MaxDiffChars + 50);
    }

    [Theory]
    [InlineData("src/Ass.Cli/appsettings.json", true)]
    [InlineData("appsettings.Production.json", true)]
    [InlineData(".env", true)]
    [InlineData("certs/server.pem", true)]
    [InlineData("src/Program.cs", false)]
    public void Sensitive_file_names(string path, bool expected) => Assert.Equal(expected, ModelCommitMessageGenerator.IsSensitive(path));

    [Theory]
    [InlineData("main", "feat(cli): add Foo.cs", "src/Ass.Cli/Foo.cs", "??")]
    [InlineData("main", "chore(cli): update Foo.cs", "src/Ass.Cli/Foo.cs", "M")]
    [InlineData("fix/crash", "fix(cli): update Foo.cs", "src/Ass.Cli/Foo.cs", "M")]
    [InlineData("main", "test(cli): update FooTests.cs", "tests/Ass.Cli.Tests/FooTests.cs", "M")]
    [InlineData("main", "docs: update README.md", "README.md", "M")]
    [InlineData("main", "ci: update release.yml", ".github/workflows/release.yml", "M")]
    [InlineData("main", "build: update Ass.Cli.csproj", "src/Ass.Cli/Ass.Cli.csproj", "M")]
    [InlineData("main", "chore: remove Old.cs", "Old.cs", "D")]
    public void Suggestion_single_file(string branch, string expected, string path, string status) =>
        Assert.Equal(expected, ConventionalCommit.Suggest([new GitStatusEntry(path, status)], branch));

    [Fact]
    public void Suggestion_for_several_files_counts_them_and_scopes_only_a_single_project()
    {
        var one = ConventionalCommit.Suggest([new("src/Ass.Agent/A.cs", "M"), new("src/Ass.Agent/B.cs", "M"), new("src/Ass.Agent/C.cs", "??")], "main");
        Assert.Equal("feat(agent): add 1 file, update 2 files", one);
        var two = ConventionalCommit.Suggest([new("src/Ass.Agent/A.cs", "M"), new("src/Ass.Cli/B.cs", "M")], "main");
        Assert.Equal("chore: update 2 files", two);                      // two projects: no scope
        var withDocs = ConventionalCommit.Suggest([new("src/Ass.Cli/A.cs", "M"), new("docs/requirements.md", "M")], "main");
        Assert.StartsWith("chore(cli):", withDocs);                      // docs do not break the scope
    }

    [Theory]
    [InlineData("feat: add x", true)]
    [InlineData("fix(cli): crash on empty input", true)]
    [InlineData("feat(api)!: drop v1", true)]
    [InlineData("Fixed the thing", false)]
    [InlineData("feat:no space", false)]
    [InlineData("feat(): x", false)]
    public void Conventional_format_check(string message, bool expected) => Assert.Equal(expected, ConventionalCommit.IsConventional(message));

    // ---- /memory ----

    [Fact]
    public async Task Memory_shows_path_sources_and_content()
    {
        var store = new StoreFake { Text = "- rule one\n## rule: r.md\n\nbody" };
        var (ctx, c, r) = Make(new SlashServices { MemoryStore = store, Memory = store });
        await r.TryExecuteAsync("/memory", ctx);
        Assert.Contains(".ass/MEMORY.md", c.Output);
        Assert.Contains(".ass/rules/r.md", c.Output);
        Assert.Contains("- rule one", c.Output);
    }

    [Fact]
    public async Task Memory_empty_hints()
    {
        var store = new StoreFake();
        var (ctx, c, r) = Make(new SlashServices { MemoryStore = store, Memory = store });
        await r.TryExecuteAsync("/memory", ctx);
        Assert.Contains("empty", c.Output);
    }

    [Fact]
    public async Task Memory_add_appends_text()
    {
        var store = new StoreFake();
        var (ctx, c, r) = Make(new SlashServices { MemoryStore = store, Memory = store });
        await r.TryExecuteAsync("/memory add always use tabs", ctx);
        Assert.Equal(["always use tabs"], store.Added);
        await r.TryExecuteAsync("/memory add", ctx);
        Assert.Single(store.Added);
        Assert.Contains("Usage: /memory add", c.Output);
    }

    [Fact]
    public async Task Memory_edit_opens_editor_or_prints_path()
    {
        var store = new StoreFake();
        var ed = new EditorFake(true);
        var (ctx, _, r) = Make(new SlashServices { MemoryStore = store, Memory = store, Editor = ed });
        await r.TryExecuteAsync("/memory edit", ctx);
        Assert.True(store.Ensured);
        Assert.Equal("/ws/.ass/MEMORY.md", ed.Opened);

        var (ctx2, c2, r2) = Make(new SlashServices { MemoryStore = store, Memory = store, Editor = new EditorFake(false) });
        await r2.TryExecuteAsync("/memory edit", ctx2);
        Assert.Contains("/ws/.ass/MEMORY.md", c2.Output);
    }

    [Fact]
    public async Task Help_lists_new_commands()
    {
        var (ctx, c, r) = Make(new SlashServices());
        await r.TryExecuteAsync("/help", ctx);
        foreach (var n in new[] { "/usage", "/budget", "/diff", "/commit", "/memory" }) Assert.Contains(n, c.Output);
    }

    // ---- chat loop budget ----

    private sealed class HeavyTurns : ITurnRunner
    {
        public int Count { get; private set; }
        public IAsyncEnumerable<AgentEvent> RunTurnAsync(string input, CancellationToken ct) { Count++; return Events(); }
        private static async IAsyncEnumerable<AgentEvent> Events() { await Task.Yield(); yield return new TurnCompleted(false, 8, 8); }
    }

    private sealed class Script(params string?[] lines) : ILineReader
    {
        private readonly Queue<string?> _q = new(lines);
        public Task<string?> ReadAsync(string prompt, CancellationToken ct) => Task.FromResult(_q.Count > 0 ? _q.Dequeue() : null);
        public void SaveHistory() { }
    }

    private static (ChatLoop Loop, HeavyTurns Turns, SessionUsage Usage, TestConsole Console) Loop(string[] lines, string keys)
    {
        var c = T.Console(interactive: true);
        var theme = T.Theme(c);
        var gate = new ConsoleGate();
        var s = new NoSession();
        var usage = new SessionUsage();
        var turns = new HeavyTurns();
        foreach (var k in keys) c.Input.PushCharacter(k);
        var events = new AgentEventRenderer(c, theme, gate, s, new WorkspaceInvalidator(new FakeWorkspace()), null, usage);
        var settings = new FakeSettings(new AssSettings { SessionTokenBudget = 10 });
        var loop = new ChatLoop(c, theme, new Script(lines), SlashCommandRegistry.CreateDefault(), s, s, s, turns, events,
            new TurnCancellation(), gate, "/w", null, usage, new SlashServices { Usage = usage }, settings);
        return (loop, turns, usage, c);
    }

    [Fact]
    public async Task Loop_declining_to_exceed_the_budget_blocks_the_next_turn()
    {
        var (loop, turns, usage, c) = Loop(["one", "two", "/budget reset", "three"], "nn");
        await loop.RunAsync(default);
        Assert.Contains("Token budget exceeded", c.Output);
        Assert.Contains("turn refused", c.Output);
        Assert.Equal(2, turns.Count);              // "one" ran, "two" refused, "three" ran after /budget reset
        Assert.True(usage.Blocked);   // "three" exceeded the fresh window again and was declined
    }

    [Fact]
    public async Task Loop_accepting_continues_without_blocking()
    {
        var (loop, turns, usage, c) = Loop(["one", "two"], "yy");
        await loop.RunAsync(default);
        Assert.Contains("Continuing", c.Output);
        Assert.Equal(2, turns.Count);
        Assert.Equal(32, usage.TotalTokens);
    }
}
