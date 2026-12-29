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

    private static AgentEvent Started(string id, string tool = "read_file") =>
        new ToolCallStarted(id, tool, new Dictionary<string, object?> { ["path"] = id + ".cs" });
    private static AgentEvent Done(string id, string tool = "read_file", string result = "ok") => new ToolCallCompleted(id, tool, result, false);

    /// <summary>What the terminal shows after the output: applies CR, LF and the erase / cursor-up sequences the renderer uses.</summary>
    private static string[] Screen(string output)
    {
        var rows = new List<string> { "" };
        int r = 0, col = 0;
        for (var i = 0; i < output.Length; i++)
        {
            switch (output[i])
            {
                case '\u001b':
                    var m = System.Text.RegularExpressions.Regex.Match(output[i..], @"^\u001b\[(\d*)[\d;]*([A-Za-z])");
                    Assert.True(m.Success);
                    i += m.Length - 1;
                    if (m.Groups[2].Value == "K") rows[r] = "";
                    else if (m.Groups[2].Value == "F") { r -= int.Parse(m.Groups[1].Value); col = 0; }
                    else if (m.Groups[2].Value == "J") { rows[r] = rows[r][..Math.Min(col, rows[r].Length)]; rows.RemoveRange(r + 1, rows.Count - r - 1); }
                    break;
                case '\r': col = 0; break;
                case '\n':
                    col = 0;
                    if (++r == rows.Count) rows.Add("");
                    break;
                default:
                    rows[r] = rows[r].PadRight(col)[..col] + output[i] + (col + 1 < rows[r].Length ? rows[r][(col + 1)..] : "");
                    col++;
                    break;
            }
        }
        if (rows[^1].Length == 0) rows.RemoveAt(rows.Count - 1); // the cursor's own empty line
        return rows.Select(x => System.Text.RegularExpressions.Regex.Replace(x.TrimEnd(), @" \d+ms$", "")).ToArray();
    }

    private static string[] ScreenAfter(params AgentEvent[] events)
    {
        var (r, c) = Make(animate: true);
        foreach (var e in events) r.Render(e);
        return Screen(c.Output);
    }

    /// <summary>The rows above the "Thinking…" line, which has to be the last one: every call is done and the model has to answer.</summary>
    private static string[] AboveThinking(string[] rows)
    {
        Assert.EndsWith(" Thinking...", rows[^1]);
        return rows[..^1];
    }

    [Fact]
    public void Parallel_calls_share_one_running_line()
    {
        var rows = ScreenAfter(Started("a"), Started("b"), Started("c", "grep"));
        Assert.EndsWith(" read_file x2, grep ...", Assert.Single(rows));
    }

    [Fact]
    public void Parallel_calls_of_one_tool_collapse_and_leave_no_running_lines() =>
        Assert.Equal(["  v read_file x3"], AboveThinking(ScreenAfter(Started("a"), Started("b"), Started("c"), Done("a"), Done("b"), Done("c"))));

    [Fact]
    public void Parallel_calls_completed_out_of_order_print_one_line_each() =>
        Assert.Equal(["  v grep(path=b.cs)", "  v read_file(path=a.cs)"],
            AboveThinking(ScreenAfter(Started("a"), Started("b", "grep"), Done("b", "grep"), Done("a"))));

    [Fact]
    public void Remaining_call_stays_visible_after_another_one_completes()
    {
        var rows = ScreenAfter(Started("a"), Started("b", "grep"), Done("a"));
        Assert.Equal(2, rows.Length);
        Assert.Equal("  v read_file(path=a.cs)", rows[0]);
        Assert.EndsWith(" grep(path=b.cs) ...", rows[1]);
    }

    private static AgentEvent Step(string parent, string tool = "grep") => new SubAgentActivity(parent, tool, new Dictionary<string, object?> { ["pattern"] = "x" });

    [Fact]
    public void Sub_agent_steps_are_shown_in_the_running_line_and_leave_nothing_behind()
    {
        Assert.EndsWith(" delegate > grep(pattern=x) ...", Assert.Single(ScreenAfter(Started("a", "delegate"), Step("a", "glob"), Step("a"))));
        Assert.EndsWith(" delegate x2 > grep(pattern=x) ...", Assert.Single(ScreenAfter(Started("a", "delegate"), Started("b", "delegate"), Step("b"))));
        Assert.EndsWith(" delegate(path=a.cs) ...", ScreenAfter(Started("a", "delegate"), Started("b", "delegate"), Step("b"), Done("b", "delegate"))[^1]);
        Assert.Equal(["  v delegate(path=a.cs)"], AboveThinking(ScreenAfter(Started("a", "delegate"), Step("a"), Done("a", "delegate"), Step("a"))));
    }

    [Fact]
    public void Sub_agent_steps_are_not_logged_without_animation()
    {
        var (r, c) = Make(animate: false);
        r.Render(Started("a", "delegate"));
        var before = c.Output;
        r.Render(Step("a"));
        Assert.Equal(before, c.Output);
    }

    [Fact]
    public void Failure_among_parallel_calls_keeps_its_own_line() =>
        Assert.Equal(["  v read_file(path=a.cs)", "  x read_file(path=b.cs) failed: ERROR boom", "  v read_file(path=c.cs)"],
            AboveThinking(ScreenAfter(Started("a"), Started("b"), Started("c"), Done("a"), Done("b", result: "ERROR boom"), Done("c"))));

    [Fact]
    public void State_event_between_parallel_results_does_not_freeze_the_running_line() =>
        Assert.Equal(["  v todos_add(path=a.cs)", "Todos 0/1", "  [ ] alpha", "  v read_file(path=b.cs)"],
            AboveThinking(ScreenAfter(Started("a", "todos_add"), Started("b"), Done("a", "todos_add"), new TodoUpdated([new TodoItemInfo(1, "alpha", false)]), Done("b"))));

    [Fact]
    public void Text_while_calls_run_is_not_mixed_with_the_running_line() =>
        Assert.Equal(["Hello", "  v read_file(path=a.cs)"], AboveThinking(ScreenAfter(Started("a"), new TextDelta("Hel"), new TextDelta("lo"), Done("a"))));

    [Fact]
    public void Running_line_never_overwrites_an_open_line_of_text()
    {
        var rows = ScreenAfter(Started("a"), new TextDelta("Hello"), new ApprovalResolved("r", "grep", Ass.Agent.Runtime.ApprovalDecision.Approve));
        Assert.Equal(2, rows.Length);
        Assert.Equal("Hello", rows[0]);
        Assert.EndsWith(" read_file(path=a.cs) ...", rows[1]);
    }

    [Fact]
    public void Cancelled_turn_leaves_a_static_line_per_unfinished_call() =>
        Assert.Equal(["  - read_file(path=a.cs) ...", "  - grep(path=b.cs) ...", "Turn cancelled."],
            ScreenAfter(Started("a"), Started("b", "grep"), new TurnCompleted(true, null, null)));

    [Fact]
    public void Blank_text_between_calls_adds_no_lines_and_keeps_the_group() =>
        Assert.Equal(["  v read_file x3"], AboveThinking(ScreenAfter(
            new TextDelta("\n\n"), Started("a"), new TextDelta("\n"), Done("a"),
            new TextDelta("\n\n"), Started("b"), Done("b"), new TextDelta(" \n"), Started("c"), Done("c"))));

    [Fact]
    public async Task Blank_text_does_not_stop_the_animation()
    {
        var (r, c) = Make(animate: true);
        r.Render(Started("a"));
        r.Render(new TextDelta("\n"));
        var before = c.Output.Length;
        for (var i = 0; i < 100 && c.Output.Length == before; i++) await Task.Delay(50);
        Assert.True(c.Output.Length > before);
        r.Render(Done("a"));
        Assert.Equal(["  v read_file(path=a.cs)"], AboveThinking(Screen(c.Output)));
    }

    [Fact]
    public void Blank_lines_are_kept_inside_a_message_but_not_around_it() =>
        Assert.Equal(["one", "", "two", "```", "", "x", "```", "  v read_file(path=a.cs)", "end"], ScreenAfter(
            new TextDelta("\n\none\n"), new TextDelta("\n"), new TextDelta("two\n```\n\nx\n```\n\n"), Started("a"), Done("a"),
            new TextDelta("\n\nend\n\n"), new TurnCompleted(false, 0, 0)));

    [Fact]
    public void Blank_lines_around_a_table_are_kept() =>
        Assert.Equal(["one", "", "a | b", "", "two"], ScreenAfter(new TextDelta("one\n\n|a|b|\n\ntwo\n")));

    [Fact]
    public void Tool_lines_are_indented_also_when_they_wrap_and_text_is_not()
    {
        var c = T.Console(width: 40);
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("agent text\n");
        r.RenderToolCall(new ToolCallStatus("shell", null, ToolCallState.Failed, null, string.Join(' ', Enumerable.Repeat("word", 25))));
        r.RenderToolRunning(new ToolCallStatus("shell", new string('x', 70), ToolCallState.Started), 0);
        var rows = Screen(c.Output);
        Assert.Equal("agent text", rows[0]);
        Assert.True(rows.Length > 3);
        Assert.All(rows[1..], row => Assert.Matches(@"^  \S", row));
        Assert.All(rows, row => Assert.True(row.Length < 40));
    }
}
