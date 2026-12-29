using Ass.Agent.Runtime;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;

namespace Ass.Cli.Tests.App;

public class ThinkingSpinnerTests
{
    private const string Clear = "\r\u001b[2K";

    private sealed class Sink : ISessionStateSink
    {
        public void ModeChanged(AgentMode mode) { }
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
    }

    private static (AgentEventRenderer Sut, Spectre.Console.Testing.TestConsole Console) Create(bool animate)
    {
        var c = T.Console();
        var sut = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), new Sink(), new WorkspaceInvalidator(new FakeWorkspace()), animate: animate);
        return (sut, c);
    }

    [Fact]
    public void Thinking_shows_from_turn_start_and_is_cleared_by_the_first_text()
    {
        var (sut, c) = Create(true);
        sut.BeginTurn();
        Assert.Contains("Thinking", c.Output);
        var before = c.Output.Length;

        sut.Render(new TextDelta("Hello"));
        var after = c.Output[before..];
        Assert.StartsWith(Clear, after);              // the line is wiped, never left on screen
        Assert.Contains("Hello", after);
        sut.EndTurn();
    }

    [Fact]
    public void Thinking_returns_after_a_tool_finishes_and_ends_with_the_turn()
    {
        var (sut, c) = Create(true);
        sut.BeginTurn();
        sut.Render(new ToolCallStarted("c1", "read_file", null));
        var mark = c.Output.Length;
        sut.Render(new ToolCallCompleted("c1", "read_file", "ok", false));
        Assert.Contains("read_file", c.Output[mark..]);
        Assert.Contains("Thinking", c.Output[mark..]);           // waiting for the model to read the result

        var mark2 = c.Output.Length;
        sut.Render(new TurnCompleted(false, 1, 1));
        Assert.StartsWith(Clear, c.Output[mark2..]);
    }

    [Fact]
    public void Thinking_does_not_return_while_another_tool_call_is_still_running()
    {
        var (sut, c) = Create(true);
        sut.BeginTurn();
        sut.Render(new ToolCallStarted("c1", "a", null));
        sut.Render(new ToolCallStarted("c2", "b", null));
        var mark = c.Output.Length;
        sut.Render(new ToolCallCompleted("c1", "a", "ok", false));
        Assert.DoesNotContain("Thinking", c.Output[mark..]);
        sut.EndTurn();
    }

    [Fact]
    public void EndTurn_clears_the_line_after_cancellation_and_is_idempotent()
    {
        var (sut, c) = Create(true);
        sut.BeginTurn();
        var mark = c.Output.Length;
        sut.EndTurn();
        Assert.StartsWith(Clear, c.Output[mark..]);
        var done = c.Output.Length;
        sut.EndTurn();
        Assert.Equal(done, c.Output.Length);
    }

    [Fact]
    public void Events_without_an_answer_keep_thinking_but_an_approval_prompt_and_an_approved_call_do_not()
    {
        var (sut, c) = Create(true);
        sut.BeginTurn();
        string After(AgentEvent ev) { var mark = c.Output.Length; sut.Render(ev); return c.Output[mark..]; }
        Assert.EndsWith("Thinking...", After(new HistoryPruned(2, 100)).TrimEnd());
        var request = new ToolApprovalRequest("r", "write_file", null, null);
        Assert.DoesNotContain("Thinking", After(new ApprovalRequested(request)));
        Assert.DoesNotContain("Thinking", After(new ApprovalResolved("r", "write_file", Ass.Agent.Runtime.ApprovalDecision.Approve)));
        Assert.Contains("Thinking", After(new ApprovalResolved("r", "write_file", Ass.Agent.Runtime.ApprovalDecision.Reject)));
        sut.EndTurn();
    }

    [Fact]
    public void EndTurn_leaves_a_static_line_for_a_call_that_never_finished()
    {
        var (sut, c) = Create(true);
        sut.BeginTurn();
        sut.Render(new ToolCallStarted("c1", "read_file", null));
        var mark = c.Output.Length;
        sut.EndTurn();
        Assert.StartsWith(Clear, c.Output[mark..]);
        Assert.Contains("read_file", c.Output[mark..]);
        Assert.EndsWith("\n", c.Output);
    }

    [Fact]
    public void Nothing_is_animated_when_output_is_not_a_terminal()
    {
        var (sut, c) = Create(false);
        sut.BeginTurn();
        sut.Render(new TextDelta("Hello"));
        sut.Render(new TurnCompleted(false, null, null));
        sut.EndTurn();
        Assert.DoesNotContain("Thinking", c.Output);
        Assert.DoesNotContain('\u001b', c.Output);
    }

    [Fact]
    public void Thinking_line_shows_elapsed_time_from_one_second()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.RenderThinking(3, TimeSpan.FromMilliseconds(400));
        Assert.DoesNotContain("0s", c.Output);
        r.RenderThinking(4, TimeSpan.FromSeconds(75.9));
        Assert.Contains("Thinking", c.Output);
        Assert.Contains("1m15s", c.Output);
    }

    private sealed class Presenter(Spectre.Console.IAnsiConsole console) : IApprovalPresenter
    {
        public Task<Ass.Cli.Ui.ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            console.Profile.Out.Writer.Write("PROMPT\n");
            return Task.FromResult(new Ass.Cli.Ui.ApprovalDecision(ApprovalChoice.Accept));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Let me check")]
    public async Task Prompt_that_overtakes_its_event_starts_on_a_line_of_its_own(string? text)
    {
        var c = T.Console();
        var gate = new ConsoleGate();
        var sut = new AgentEventRenderer(c, T.Theme(c), gate, new Sink(), new WorkspaceInvalidator(new FakeWorkspace()), animate: true);
        sut.BeginTurn();
        if (text is not null) sut.Render(new TextDelta(text));
        var request = new ToolApprovalRequest("r", "run_shell", null, null);

        await new ApprovalHandlerAdapter(new Presenter(c), gate).DecideAsync(request, default);   // ApprovalRequested is not rendered yet

        Assert.EndsWith((text is null ? Clear : text + "\n") + "PROMPT\n", c.Output);
        var mark = c.Output.Length;
        sut.Render(new ApprovalRequested(request));
        Assert.Equal(mark, c.Output.Length);   // and the late event leaves the prompt alone
        sut.EndTurn();
    }
}
