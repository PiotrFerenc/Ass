using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Startup;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console;

namespace Ass.Cli.Tests.Ui;

/// <summary>Smaller behaviours of prompts, renderers and commands that had no test.</summary>
public class UiGapTests
{
    private static readonly (char Key, string Label)[] Options = [('s', "save"), ('b', "skip")];

    // ---- single-key choice ----

    [Fact]
    public async Task Choice_on_a_non_interactive_console_chooses_nothing_and_says_so()
    {
        var c = T.Console();
        Assert.Null(await KeyPrompt.ChooseAsync(c, T.Theme(c), "Keep it?", Options, default));
        Assert.Contains("Keep it?", c.Output);
        Assert.Contains("Non-interactive console: nothing chosen.", c.Output);
        Assert.DoesNotContain("save", c.Output);   // options that cannot be picked are not offered
    }

    [Fact]
    public async Task Choice_ignores_other_keys_and_accepts_an_option_in_either_case()
    {
        var c = T.Console(interactive: true);
        c.Input.PushCharacter('z');
        c.Input.PushKey(ConsoleKey.Enter);
        c.Input.PushCharacter('B');
        c.Input.PushCharacter('s');   // never read
        Assert.Equal('b', await KeyPrompt.ChooseAsync(c, T.Theme(c), "Keep it?", Options, default));
        Assert.Contains("s save", c.Output);
        Assert.Contains("b skip", c.Output);
    }

    [Fact]
    public async Task Choice_is_abandoned_with_escape()
    {
        var c = T.Console(interactive: true);
        c.Input.PushKey(ConsoleKey.Escape);
        c.Input.PushCharacter('s');
        Assert.Null(await KeyPrompt.ChooseAsync(c, T.Theme(c), "Keep it?", Options, default));
    }

    // ---- diff ----

    [Fact]
    public void Diff_metadata_lines_are_shown_without_line_numbers_and_do_not_shift_the_numbering()
    {
        var c = T.Console(width: 80);
        new DiffRenderer(c, T.Theme(c)).Render("diff --git a/a.cs b/a.cs\nindex 1a2b3c..4d5e6f 100644\n--- a/a.cs\n+++ b/a.cs\n@@ -7,2 +7,2 @@\n-old\n\\ No newline at end of file\n+new\n ctx");

        var lines = c.Output.Split('\n').Select(l => l.TrimEnd()).ToArray();
        Assert.Contains("index 1a2b3c..4d5e6f 100644", lines);
        Assert.Contains(new string(' ', 11) + "\\ No newline at end of file", lines);
        Assert.Contains(lines, l => l.StartsWith("    7       -old", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("          7 +new", StringComparison.Ordinal));
        Assert.Contains("    8     8  ctx", lines);   // the marker line counted for neither side
    }

    // ---- slash commands ----

    private sealed class NoSession : ISessionControl, ISessionCatalog, IUndoAction
    {
        public AgentMode Mode => AgentMode.Plan;
        public string Model => "m";
        public IReadOnlyList<TodoItem> Todos => [];
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) => Task.CompletedTask;
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("");
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(false);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(false, ""));
    }

    private sealed class CancelledCommand : ISlashCommand
    {
        public string Name => "slow";
        public string Description => "is interrupted";
        public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx) => throw new OperationCanceledException();
    }

    private sealed class MemoryStore : IProjectMemoryStore
    {
        public int Calls { get; private set; }
        public string MemoryFilePath => ".ass/MEMORY.md";
        public Task<IReadOnlyList<string>> ListSourcesAsync(CancellationToken ct) { Calls++; return Task.FromResult<IReadOnlyList<string>>([]); }
        public Task<Result<string>> EnsureFileAsync(CancellationToken ct) { Calls++; return Task.FromResult(Result<string>.Ok("/w/.ass/MEMORY.md")); }
        public Task<Result> AppendAsync(string text, CancellationToken ct) { Calls++; return Task.FromResult(Result.Ok()); }
    }

    private static (SlashContext Ctx, Spectre.Console.Testing.TestConsole C, SlashCommandRegistry R) Commands(SlashServices? services = null)
    {
        var c = T.Console();
        var s = new NoSession();
        var r = SlashCommandRegistry.CreateDefault();
        return (new SlashContext(c, T.Theme(c), s, s, s, r, default, services), c, r);
    }

    [Fact]
    public async Task Command_interrupted_with_ctrl_c_is_reported_as_cancelled_and_does_not_fall_through_to_the_agent()
    {
        var (ctx, c, r) = Commands();
        r.Register(new CancelledCommand());

        Assert.True(await r.TryExecuteAsync("/slow now", ctx));   // handled: the line must not be sent as a prompt

        Assert.Contains("Cancelled.", c.Output);
        Assert.False(ctx.ExitRequested);
    }

    [Fact]
    public async Task Memory_with_an_unknown_subcommand_shows_the_usage_and_touches_nothing()
    {
        var store = new MemoryStore();
        var (ctx, c, r) = Commands(new SlashServices { MemoryStore = store });

        await r.TryExecuteAsync("/memory remove everything", ctx);

        Assert.Contains("Usage: /memory [edit|add <text>]", c.Output);
        Assert.Equal(0, store.Calls);
    }

    // ---- line editor ----

    private sealed class Keys(params ConsoleKeyInfo[] keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public ConsoleKeyInfo ReadKey() => _q.Dequeue();
    }

    private static ConsoleKeyInfo Ch(char c) => new(c, ConsoleKey.A, false, false, false);

    [Fact]
    public void Ctrl_d_with_text_on_the_line_does_not_end_the_input()
    {
        var ctrlD = new ConsoleKeyInfo('\u0004', ConsoleKey.D, shift: false, alt: false, control: true);
        var editor = new LineEditor(new Keys(Ch('a'), ctrlD, Ch('b'), new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)), new StringWriter(), null);

        Assert.Equal("ab", editor.ReadLine("> "));
    }

    // ---- first run ----

    [Fact]
    public void First_run_guidance_names_a_problem_it_has_no_wording_for_as_it_is()
    {
        var c = T.Console(width: 200);
        var paths = new AppPaths("w", "d", "prog");

        FirstRunGuidance.Render(c, T.Theme(c), paths, ["model", "endpoint-unreachable"], [new FakeProvider("openai")]);

        Assert.Contains("Missing: model, endpoint-unreachable", c.Output);
        Assert.Contains(paths.AppSettingsFile, c.Output);
    }

    // ---- banner ----

    [Theory]
    [InlineData(false, "38;2;217;107;79")]
    [InlineData(true, "38;2;138;46;26")]
    public void Coloured_logo_fades_from_the_accent_colour_to_the_theme_coral(bool light, string lastLineColour)
    {
        var sw = new StringWriter();
        var c = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, ColorSystem = ColorSystemSupport.TrueColor,
            Out = new AnsiConsoleOutput(sw), Interactive = InteractionSupport.No,
        });
        c.Profile.Width = 100;
        var theme = new Theme(useColor: true, unicode: false, light);

        Banner.RenderLogo(c, theme);

        var lines = sw.ToString().Split('\n').Where(l => l.Contains("38;2;")).ToArray();
        Assert.True(lines.Length >= 3, sw.ToString());
        var accent = theme.Accent.Foreground;
        Assert.Contains($"38;2;{accent.R};{accent.G};{accent.B}", lines[0]);
        Assert.Contains(lastLineColour, lines[^1]);
        Assert.Equal(lines.Length, lines.Select(l => l[..l.IndexOf('m')]).Distinct().Count());   // every row has its own step of the gradient
    }

    [Fact]
    public void Logo_is_left_out_when_the_terminal_is_too_narrow_for_it()
    {
        var c = T.Console(width: 12);
        Banner.RenderLogo(c, T.Theme(c));
        Assert.Equal("", c.Output);
    }

    // ---- workspace invalidation ----

    [Theory]
    [InlineData(ToolNames.CopyPath)]
    [InlineData(ToolNames.MovePath)]
    [InlineData(ToolNames.DeletePath)]
    [InlineData(ToolNames.CopyPaths)]
    [InlineData(ToolNames.MovePaths)]
    [InlineData(ToolNames.DeletePaths)]
    [InlineData(ToolNames.NuGetAdd)]
    [InlineData(ToolNames.ApplyProjectEdit)]
    [InlineData(ToolNames.ApplyFormatCode)]
    [InlineData(ToolNames.ApplyDelegatedEdits)]
    public void Tools_that_change_what_the_solution_compiles_reload_the_workspace_and_say_so(string tool)
    {
        var ws = new FakeWorkspace();
        using var sut = new WorkspaceInvalidator(ws);
        sut.OnToolStarted("c", null);

        Assert.True(sut.OnToolCompleted("c", tool));

        Assert.Equal(1, ws.Invalidations);
    }
}
