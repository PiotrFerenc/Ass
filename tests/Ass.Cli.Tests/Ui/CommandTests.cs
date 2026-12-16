using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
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
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionSummary>>([new("s1", "first", DateTimeOffset.UnixEpoch), new("s2", "second", DateTimeOffset.UnixEpoch.AddDays(1))]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "undone 2 files"));
    }

    private static (SlashContext ctx, TestConsole c, Fake f, SlashCommandRegistry r) Setup(bool interactive = false)
    {
        var c = T.Console(interactive);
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
}
