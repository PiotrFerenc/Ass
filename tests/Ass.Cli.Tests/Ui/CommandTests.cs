using Ass.Agent.Runtime;
using Ass.Application.Models;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

public class CommandTests
{
    private sealed class Fake : ISessionControl, ISessionCatalog, IUndoAction
    {
        public AgentMode Mode { get; set; } = AgentMode.Plan;
        public string Model { get; set; } = "m1";
        public IReadOnlyList<TodoItem> Todos { get; set; } = [new("t", TodoStatus.Pending)];
        public List<string> Calls { get; } = [];
        public Task SetModeAsync(AgentMode m, CancellationToken ct) { Mode = m; return Task.CompletedTask; }
        public Task<ModelChangeResult> SetModelAsync(string m, CancellationToken ct) { Model = m; return Task.FromResult(new ModelChangeResult(true, "warn-incompatible")); }
        public Task ClearAsync(CancellationToken ct) { Calls.Add("clear"); return Task.CompletedTask; }
        public Task<string> CompactAsync(CancellationToken ct) { Calls.Add("compact"); return Task.FromResult("Conversation compacted."); }
        public Task<bool> ResumeAsync(string id, CancellationToken ct) { Calls.Add("resume:" + id); return Task.FromResult(true); }
        public IReadOnlyList<ConversationExchange> Recent { get; set; } = [];
        public IReadOnlyList<ConversationExchange> RecentExchanges(int count) => Recent.TakeLast(count).ToList();
        public IReadOnlyList<SessionSummary> Sessions { get; set; } = [new("s1", "first", DateTimeOffset.UnixEpoch), new("s2", "second", DateTimeOffset.UnixEpoch.AddDays(1))];
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult(Sessions);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "undone 2 files"));
    }

    private static (SlashContext ctx, TestConsole c, Fake f, SlashCommandRegistry r) Setup(bool interactive = false, int width = 100)
    {
        var c = T.Console(interactive, width);
        var f = new Fake();
        var r = SlashCommandRegistry.CreateDefault();
        return (new SlashContext(c, T.Theme(c), f, f, f, r), c, f, r);
    }

    [Theory]
    [InlineData("/help", "help", 0)]
    [InlineData("/Mode plan", "mode", 1)]
    [InlineData("/model \"my model\"", "model", 1)]
    public void Parser_parses(string line, string name, int args)
    {
        var p = SlashCommandParser.Parse(line)!;
        Assert.Equal(name, p.Name);
        Assert.Equal(args, p.Args.Count);
    }

    [Fact]
    public void Parser_quotes() => Assert.Equal("my model", SlashCommandParser.Parse("/model \"my model\"")!.Args[0]);

    [Theory]
    [InlineData("hello")]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/ x")]
    [InlineData("/usr/bin/x")]
    [InlineData("//comment")]
    public void Parser_ignores_non_commands(string line) => Assert.Null(SlashCommandParser.Parse(line));

    [Fact]
    public async Task Unknown_command_suggests()
    {
        var (ctx, c, _, r) = Setup();
        Assert.True(await r.TryExecuteAsync("/hlep", ctx));
        Assert.Contains("Did you mean /help", c.Output);
        Assert.False(await r.TryExecuteAsync("plain text", ctx));
    }

    [Fact]
    public async Task Help_lists_all()
    {
        var (ctx, c, _, r) = Setup();
        await r.TryExecuteAsync("/help", ctx);
        foreach (var n in new[] { "/help", "/exit", "/clear", "/todos", "/mode", "/resume", "/model", "/compact", "/undo" })
            Assert.Contains(n, c.Output);
    }

    [Fact]
    public async Task Exit_sets_flag()
    {
        var (ctx, _, _, r) = Setup();
        await r.TryExecuteAsync("/exit", ctx);
        Assert.True(ctx.ExitRequested);
    }

    [Fact]
    public async Task Mode_show_and_switch()
    {
        var (ctx, c, f, r) = Setup();
        await r.TryExecuteAsync("/mode", ctx);
        Assert.Contains("[PLAN]", c.Output);
        await r.TryExecuteAsync("/mode execute", ctx);
        Assert.Equal(AgentMode.Execute, f.Mode);
        await r.TryExecuteAsync("/mode bogus", ctx);
        Assert.Contains("Unknown mode", c.Output);
    }

    [Fact]
    public async Task Todos_model_compact_clear_undo()
    {
        var (ctx, c, f, r) = Setup();
        await r.TryExecuteAsync("/todos", ctx);
        Assert.Contains("[ ] t", c.Output);
        await r.TryExecuteAsync("/model x2", ctx);
        Assert.Equal("x2", f.Model);
        Assert.Contains("warn-incompatible", c.Output);
        await r.TryExecuteAsync("/compact", ctx);
        await r.TryExecuteAsync("/clear", ctx);
        Assert.Equal(["compact", "clear"], f.Calls);
        await r.TryExecuteAsync("/undo", ctx);
        Assert.Contains("undone 2 files", c.Output);
    }

    [Fact]
    public async Task Resume_with_id_and_picker()
    {
        var (ctx, _, f, r) = Setup();
        await r.TryExecuteAsync("/resume abc", ctx);
        Assert.Equal("resume:abc", f.Calls[0]);

        var (ctx2, c2, f2, r2) = Setup(interactive: true);
        c2.Input.PushKey(ConsoleKey.Enter); // newest first => s2
        await r2.TryExecuteAsync("/resume", ctx2);
        Assert.Equal("resume:s2", f2.Calls[0]);
    }

    [Fact]
    public async Task Resume_non_interactive_lists()
    {
        var (ctx, c, f, r) = Setup();
        await r.TryExecuteAsync("/resume", ctx);
        Assert.Empty(f.Calls);
        Assert.Contains("s1", c.Output);
    }

    [Fact]
    public async Task Resume_shows_the_last_exchanges_with_the_answer_as_markdown()
    {
        var (ctx, c, f, r) = Setup();
        f.Recent = [new("oldest", "gone"), new("first question", "**bold** answer"), new("second question", null)];
        await r.TryExecuteAsync("/resume abc", ctx);
        Assert.DoesNotContain("oldest", c.Output);
        Assert.Contains("> first question", c.Output);
        Assert.Contains("bold answer", c.Output);
        Assert.Contains("> second question", c.Output);
        Assert.True(c.Output.IndexOf("Resumed session", StringComparison.Ordinal) < c.Output.IndexOf("first question", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resume_bounds_long_messages_and_closes_a_cut_code_block()
    {
        var (ctx, c, f, r) = Setup();
        f.Recent = [new(new string('q', 5000), "```csharp\n" + string.Join('\n', Enumerable.Range(1, 500).Select(i => $"line{i};")) + "\n```")];
        await r.TryExecuteAsync("/resume abc", ctx);
        Assert.Equal(500, c.Output.Count(ch => ch == 'q'));
        Assert.Contains("line20;", c.Output);
        Assert.DoesNotContain("line30;", c.Output);
        Assert.EndsWith("```\n...\n", c.Output);
    }

    [Fact]
    public async Task Resume_picker_is_cancelled_with_escape()
    {
        var (ctx, c, f, r) = Setup(interactive: true);
        c.Input.PushKey(ConsoleKey.Escape);
        await r.TryExecuteAsync("/resume", ctx);
        Assert.Empty(f.Calls);
        Assert.Contains("Cancelled.", c.Output);
    }

    [Fact]
    public async Task Resume_picker_searches_titles_with_markup_and_line_breaks()
    {
        var (ctx, c, f, r) = Setup(interactive: true);
        f.Sessions = [new("s1", "fix [red] and\n[/] tags", DateTimeOffset.UtcNow.AddHours(-3)), new("s2", new string('w', 300), DateTimeOffset.UtcNow)];
        c.Input.PushText("[red] and [/]");
        c.Input.PushKey(ConsoleKey.Enter);
        await r.TryExecuteAsync("/resume", ctx);
        Assert.Equal("resume:s1", f.Calls[0]);
        Assert.Contains("3 h ago", c.Output);
    }

    [Theory]
    [InlineData(-5, "just now")]
    [InlineData(30, "just now")]
    [InlineData(5 * 60, "5 min ago")]
    [InlineData(3 * 3600 + 5, "3 h ago")]
    [InlineData(30 * 3600, "1 day ago")]
    [InlineData(5 * 86400, "5 days ago")]
    public void Relative_time(int secondsAgo, string expected) =>
        Assert.Equal(expected, BuiltInCommands.RelativeTime(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(secondsAgo)));

    [Fact]
    public void Relative_time_of_an_old_session_is_its_date()
    {
        var then = new DateTimeOffset(new DateTime(2024, 3, 5, 12, 0, 0, DateTimeKind.Local));
        Assert.Equal("2024-03-05", BuiltInCommands.RelativeTime(then, then.AddDays(40)));
    }

    private sealed class Foreign : ISlashCommand
    {
        public string Name => "foreign";
        public string Description => "registered by others";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(100)]
    [InlineData(50)]
    public async Task Help_groups_the_commands_and_lists_the_shortcuts(int width)
    {
        var (ctx, c, _, r) = Setup(width: width);
        r.Register(new Foreign());
        await r.TryExecuteAsync("/help", ctx);
        var o = c.Output;
        var lines = o.Split('\n').ToList();
        int At(string start) { var i = lines.FindIndex(l => l.StartsWith(start, StringComparison.Ordinal)); Assert.True(i >= 0, start); return i; }
        int[] order = [At("Session"), At("  /resume"), At("Model and mode"), At("  /mode "), At("Changes and git"), At("  /undo"), At("Knowledge and skills"), At("  /learn"), At("Other"), At("  /foreign"), At("Keyboard shortcuts"), At("  Shift+Tab")];
        Assert.Equal(order.Order(), order);
        foreach (var key in new[] { "Ctrl+R", "Ctrl+A", "Ctrl+Left", "Ctrl+W", "Shift+Enter or trailing \\", "Ctrl+C", "Ctrl+D", "@" }) Assert.Contains(key, o);
        Assert.All(r.Commands, cmd => Assert.Contains("  " + cmd.Usage, o.Replace("\n", "")));
    }

    // ---- /theme ----

    private static (SlashContext Ctx, TestConsole C, FakeSettings S, SlashCommandRegistry R) ThemeSetup(string? assTheme = null, ThemeSetting saved = ThemeSetting.Auto)
    {
        var (basic, c, f, r) = Setup();
        var s = new FakeSettings(new AssSettings { Theme = saved });
        var services = new SlashServices { Settings = s, ReadEnvironment = k => k == "ASS_THEME" ? assTheme : null };
        return (new SlashContext(c, new Theme(true, false), f, f, f, r, default, services), c, s, r);
    }

    [Fact]
    public async Task Theme_shows_the_current_one()
    {
        var (ctx, c, s, r) = ThemeSetup();
        await r.TryExecuteAsync("/theme", ctx);
        Assert.Contains("Theme: dark (setting: auto)", c.Output);
        Assert.Empty(s.Saved);
    }

    [Fact]
    public async Task Theme_switches_at_once_and_is_saved()
    {
        var (ctx, c, s, r) = ThemeSetup(saved: ThemeSetting.Light);   // what LoadAsync gives after the save
        var shared = ctx.Theme;
        await r.TryExecuteAsync("/theme LIGHT", ctx);
        Assert.True(shared.Light);
        Assert.Equal(("Theme", (object?)"light", true), Assert.Single(s.Saved));
        Assert.Contains("Theme set to light.", c.Output);
        Assert.DoesNotContain("wins over", c.Output);
        Assert.DoesNotContain("overridden", c.Output);
    }

    [Fact]
    public async Task Theme_tells_when_the_environment_wins_over_the_saved_value()
    {
        var (ctx, c, s, r) = ThemeSetup(assTheme: "dark");
        await r.TryExecuteAsync("/theme light", ctx);
        Assert.True(ctx.Theme.Light);
        Assert.Single(s.Saved);
        Assert.Contains("ASS_THEME=dark wins", c.Output);

        var (ctx2, c2, _, r2) = ThemeSetup(saved: ThemeSetting.Dark);    // the save has no effect: Ass__Theme comes from the environment
        await r2.TryExecuteAsync("/theme light", ctx2);
        Assert.Contains("ASS_Ass__Theme", c2.Output);
    }

    [Theory]
    [InlineData("pink")]
    [InlineData("1")]
    public async Task Theme_rejects_other_values(string value)
    {
        var (ctx, c, s, r) = ThemeSetup();
        await r.TryExecuteAsync("/theme " + value, ctx);
        Assert.Contains("Use light, dark or auto", c.Output);
        Assert.Empty(s.Saved);
    }
}
