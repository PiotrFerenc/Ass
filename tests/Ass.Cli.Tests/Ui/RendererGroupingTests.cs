using Ass.Agent.Runtime;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Tests.Ui;

public class RendererGroupingTests
{
    private sealed class Sink : ISessionStateSink
    {
        public List<IReadOnlyList<TodoItem>> Todos { get; } = [];
        public void TodosChanged(IReadOnlyList<TodoItem> todos) => Todos.Add(todos);
        public void ModeChanged(AgentMode mode) { }
    }


    private static (AgentEventRenderer R, Spectre.Console.Testing.TestConsole C) Make(bool animate, StatusBar? bar = null, ISessionControl? session = null)
    {
        var c = T.Console();
        var r = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), new Sink(), new WorkspaceInvalidator(new FakeWorkspace()), null, null, animate, bar, session);
        r.BeginTurn();
        return (r, c);
    }

    private static void Call(AgentEventRenderer r, string id, string tool, string result = "ok", bool err = false)
    {
        r.Render(new ToolCallStarted(id, tool, new Dictionary<string, object?> { ["path"] = id + ".cs" }));
        r.Render(new ToolCallCompleted(id, tool, result, err));
    }

    [Fact]
    public void Successive_same_tool_calls_collapse_into_counter()
    {
        var (r, c) = Make(animate: true);
        for (var i = 0; i < 5; i++) Call(r, "c" + i, "read_file");
        Assert.Contains("read_file x3", c.Output);
        Assert.Contains("read_file x5", c.Output);
        Assert.Contains("\u001b[2F\u001b[J", c.Output); // first collapse rewinds the two earlier rows
        Assert.Contains("\u001b[1F\u001b[J", c.Output);
    }

    [Fact]
    public void Two_calls_are_not_collapsed_and_errors_stay_separate()
    {
        var (r, c) = Make(animate: true);
        Call(r, "a", "read_file"); Call(r, "b", "read_file");
        Call(r, "c", "read_file", "ERROR boom");
        Call(r, "d", "read_file");
        Assert.DoesNotContain(" x3", c.Output);
        Assert.Contains("x read_file(path=c.cs) failed", c.Output);
    }

    [Fact]
    public void Text_or_other_tool_breaks_group()
    {
        var (r, c) = Make(animate: true);
        Call(r, "a", "read_file"); Call(r, "b", "read_file");
        r.Render(new TextDelta("hi\n"));
        Call(r, "c", "read_file");
        Call(r, "d", "grep"); Call(r, "e", "read_file");
        Assert.DoesNotContain(" x3", c.Output);
    }

    [Fact]
    public void Non_animated_mode_logs_every_line()
    {
        var (r, c) = Make(animate: false);
        for (var i = 0; i < 4; i++) Call(r, "c" + i, "read_file");
        Assert.DoesNotContain(" x", c.Output);
        Assert.DoesNotContain("\u001b[", c.Output);
        for (var i = 0; i < 4; i++) Assert.Contains($"read_file(path=c{i}.cs)", c.Output);
    }

    [Fact]
    public void Todo_single_status_change_prints_one_line()
    {
        var (r, c) = Make(animate: false);
        r.Render(new TodoUpdated([new TodoItemInfo(1, "alpha", false), new TodoItemInfo(2, "beta", false)]));
        Assert.Contains("Todos 0/2", c.Output);
        r.Render(new TodoUpdated([new TodoItemInfo(1, "alpha", true), new TodoItemInfo(2, "beta", false)]));
        Assert.Contains("v alpha (1/2)", c.Output);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(c.Output, "Todos "));
        r.Render(new TodoUpdated([new TodoItemInfo(1, "alpha", true), new TodoItemInfo(2, "beta", false), new TodoItemInfo(3, "g", false)]));
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(c.Output, "Todos ").Count);
    }

    [Fact]
    public void Mode_message_not_repeated_when_unchanged()
    {
        var (r, c) = Make(animate: false);
        r.Render(new ModeChanged("plan"));
        r.Render(new ModeChanged("plan"));
        r.Render(new ModeChanged("execute"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(c.Output, @"\[PLAN\]"));
        Assert.Contains("[EXECUTE]", c.Output);
    }

    [Fact]
    public void Token_line_only_when_nonzero_and_no_status_bar()
    {
        var (r, c) = Make(animate: false);
        r.Render(new TurnCompleted(false, 0, 0));
        Assert.DoesNotContain("tokens", c.Output);
        r.Render(new TurnCompleted(false, 7, 3));
        Assert.Contains("7 in · 3 out tokens", c.Output);

        var bar = new StatusBar(new StringWriter(), T.Theme(c), active: true, () => 40, () => 100);
        bar.Enable();
        var (r2, c2) = Make(animate: false, bar);
        r2.Render(new TurnCompleted(false, 7, 3));
        Assert.DoesNotContain("tokens", c2.Output);
    }
}
