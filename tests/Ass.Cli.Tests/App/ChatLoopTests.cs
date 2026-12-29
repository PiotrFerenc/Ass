using Ass.Agent.Runtime;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.App;

/// <summary>What the loop does around a turn: mode toggle, failed and cancelled turns, the /learn hint and the context warning.</summary>
public class ChatLoopTests
{
    /// <summary>Feeds lines; a step may also act like the key-reader thread (Shift+Tab) before its line is returned.</summary>
    private sealed class Reader(params object?[] steps) : ILineReader
    {
        private readonly Queue<object?> _steps = new(steps);
        public Action? OnToggleMode { get; set; }
        public bool Saved { get; private set; }
        public Task<string?> ReadAsync(string prompt, CancellationToken ct)
        {
            while (_steps.Count > 0)
            {
                var step = _steps.Dequeue();
                if (step is Action<Reader> act) { act(this); continue; }
                return Task.FromResult((string?)step);
            }
            return Task.FromResult<string?>(null);
        }
        public void SaveHistory() => Saved = true;
    }

    private sealed class Session : ISessionControl, ISessionCatalog, IUndoAction, ISessionStateSink
    {
        public AgentMode Mode { get; private set; } = AgentMode.Plan;
        public string Model => "fake-model";
        public IReadOnlyList<TodoItem> Todos => [];
        public int Compactions { get; private set; }
        public Func<string> Compact { get; set; } = () => "Conversation compacted into a fresh session.";
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) { Mode = mode; return Task.CompletedTask; }
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) { Compactions++; return Task.FromResult(Compact()); }
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "undone"));
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
        public void ModeChanged(AgentMode mode) => Mode = mode;
    }

    /// <summary>Each turn plays the next script: events to yield, or an exception to throw from the stream.</summary>
    private sealed class Turns(params object[] scripts) : ITurnRunner
    {
        private readonly Queue<object> _scripts = new(scripts);
        public List<string> Inputs { get; } = [];
        public IAsyncEnumerable<AgentEvent> RunTurnAsync(string input, CancellationToken ct)
        {
            Inputs.Add(input);
            return Play(_scripts.Count > 0 ? _scripts.Dequeue() : Array.Empty<AgentEvent>());
        }
        private static async IAsyncEnumerable<AgentEvent> Play(object script)
        {
            await Task.Yield();
            if (script is Exception ex) throw ex;
            foreach (var e in (AgentEvent[])script) yield return e;
        }
    }

    private sealed record Sut(ChatLoop Loop, TestConsole Console, Session Session, Turns Turns, Reader Reader, SessionUsage Usage, StringWriter Bar);

    private static Sut Make(Reader reader, Turns turns, AssSettings? settings = null, string keys = "", bool statusBar = false, SessionJournal? journal = null, TerminalNotifier? notifier = null)
    {
        var console = T.Console(interactive: true, width: 200);
        foreach (var k in keys) console.Input.PushCharacter(k);
        var theme = T.Theme(console);
        var gate = new ConsoleGate();
        var session = new Session();
        var usage = new SessionUsage();
        var barOut = new StringWriter();
        var bar = statusBar ? new StatusLine(new StatusBar(barOut, theme, true, () => 24, () => 80), session, gate, "/w", usage) : null;
        var events = new AgentEventRenderer(console, theme, gate, session, new WorkspaceInvalidator(new FakeWorkspace()), null, usage, animate: false);
        var loop = new ChatLoop(console, theme, reader, SlashCommandRegistry.CreateDefault(), session, session, session, turns, events,
            new TurnCancellation(), gate, "/w", bar, usage, new SlashServices { Usage = usage }, new FakeSettings(settings ?? new AssSettings()), journal, notifier);
        return new Sut(loop, console, session, turns, reader, usage, barOut);
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    // ---- Shift+Tab ----

    [Fact]
    public async Task Shift_tab_switches_between_plan_and_execute_while_the_prompt_waits()
    {
        var seen = new List<AgentMode>();
        Sut sut = null!;
        var reader = new Reader(
            (Action<Reader>)(r => { r.OnToggleMode!(); seen.Add(sut.Session.Mode); }),
            (Action<Reader>)(r => { r.OnToggleMode!(); seen.Add(sut.Session.Mode); }),
            null);
        sut = Make(reader, new Turns());

        await sut.Loop.RunAsync(default);

        Assert.Equal([AgentMode.Execute, AgentMode.Plan], seen);
        Assert.True(reader.Saved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Notifications_setting_reaches_the_notifier(bool on)
    {
        var notifier = new TerminalNotifier(new StringWriter(), true, _ => null) { Enabled = !on };
        await Make(new Reader(), new Turns(), new AssSettings { Notifications = on }, notifier: notifier).Loop.RunAsync(default);
        Assert.Equal(on, notifier.Enabled);
    }

    [Fact]
    public async Task Shift_tab_keeps_the_usage_on_the_status_bar()
    {
        Sut sut = null!;
        var painted = "";
        var reader = new Reader("go", (Action<Reader>)(r =>
        {
            var before = sut.Bar.ToString().Length;
            r.OnToggleMode!();
            painted = sut.Bar.ToString()[before..];
        }), null);
        sut = Make(reader, new Turns((object)new AgentEvent[] { new TurnCompleted(false, 1500, 20) }), statusBar: true);

        await sut.Loop.RunAsync(default);

        Assert.Contains("EXECUTE", painted);
        Assert.Contains("1.5k/20 tok", painted);
    }

    [Fact]
    public async Task Shift_tab_repaints_the_status_bar_with_the_new_mode_at_once()
    {
        Sut sut = null!;
        var painted = "";
        var reader = new Reader(
            (Action<Reader>)(r =>
            {
                var before = sut.Bar.ToString().Length;
                r.OnToggleMode!();
                painted = sut.Bar.ToString()[before..];
            }),
            null);
        sut = Make(reader, new Turns(), statusBar: true);

        await sut.Loop.RunAsync(default);

        Assert.Contains("EXECUTE", painted);
        Assert.Contains("fake-model", painted);
        Assert.DoesNotContain("PLAN", painted);
    }

    // ---- turns that do not end normally ----

    [Fact]
    public async Task Failed_turn_is_reported_and_the_loop_takes_the_next_prompt()
    {
        var sut = Make(new Reader("one", "two"), new Turns(new InvalidOperationException("provider exploded"), new AgentEvent[] { new TextDelta("second answer") }));

        await sut.Loop.RunAsync(default);

        Assert.Contains("x Turn failed: provider exploded", sut.Console.Output);
        Assert.Equal(["one", "two"], sut.Turns.Inputs);
        Assert.Contains("second answer", sut.Console.Output);
        Assert.True(sut.Reader.Saved);
    }

    [Fact]
    public async Task Cancelled_turn_is_reported_and_the_loop_takes_the_next_prompt()
    {
        var sut = Make(new Reader("one", "two"), new Turns(new OperationCanceledException(), new AgentEvent[] { new TextDelta("second answer") }));

        await sut.Loop.RunAsync(default);

        Assert.Contains("Turn cancelled.", sut.Console.Output);
        Assert.DoesNotContain("Turn failed", sut.Console.Output);
        Assert.Equal(["one", "two"], sut.Turns.Inputs);
        Assert.Contains("second answer", sut.Console.Output);
    }

    [Fact]
    public async Task Exit_requested_before_the_loop_starts_reads_no_prompt_but_saves_history()
    {
        var console = T.Console();
        var theme = T.Theme(console);
        var gate = new ConsoleGate();
        var session = new Session();
        var turns = new Turns();
        var reader = new Reader("never read");
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var cancellation = new TurnCancellation(time);
        cancellation.OnCancelPressed();
        Assert.Equal(CancelOutcome.ExitRequested, cancellation.OnCancelPressed());
        var events = new AgentEventRenderer(console, theme, gate, session, new WorkspaceInvalidator(new FakeWorkspace()));
        var loop = new ChatLoop(console, theme, reader, SlashCommandRegistry.CreateDefault(), session, session, session, turns, events, cancellation, gate, "/w");

        await loop.RunAsync(default);

        Assert.Empty(turns.Inputs);
        Assert.True(reader.Saved);
    }

    // ---- /learn hint ----

    private static AgentEvent[] FailedCall(string id) =>
        [new ToolCallStarted(id, "read_file", new Dictionary<string, object?> { ["path"] = id }), new ToolCallCompleted(id, "read_file", "ERROR [x]: nope", true)];

    [Fact]
    public async Task Learn_is_suggested_once_after_a_turn_with_several_failed_steps()
    {
        var journal = new SessionJournal();
        var sut = Make(new Reader("one", "two"), new Turns((AgentEvent[])[.. FailedCall("a"), .. FailedCall("b")], new AgentEvent[] { new TextDelta("fine") }), journal: journal);

        await sut.Loop.RunAsync(default);

        Assert.Equal(1, Count(sut.Console.Output, "this session had 2 failed or rejected step(s); /learn can turn them into lessons"));
        Assert.Contains("USER: one", journal.Render());
        Assert.Contains("TOOL read_file", journal.Render());
    }

    [Fact]
    public async Task Learn_is_not_suggested_after_a_single_failed_step()
    {
        var sut = Make(new Reader("one"), new Turns((object)FailedCall("a")), journal: new SessionJournal());

        await sut.Loop.RunAsync(default);

        Assert.DoesNotContain("/learn can turn them", sut.Console.Output);
        Assert.Contains("Read a failed", sut.Console.Output);   // the turn did run
    }

    // ---- context warning / compaction offer ----

    private static AgentEvent[] FullContext() => [new TurnCompleted(false, 800, 10, LastInputTokens: 800)];

    private static AssSettings Window(int compactionPercent) => new() { MaxContextWindowTokens = 1000, CompactionThresholdPercent = compactionPercent };

    [Fact]
    public async Task Full_context_only_warns_when_the_compaction_offer_is_disabled()
    {
        var sut = Make(new Reader("one", "two"), new Turns(FullContext(), FullContext()), Window(0));

        await sut.Loop.RunAsync(default);

        Assert.Equal(1, Count(sut.Console.Output, "about 80% of the context window is used; consider /compact or /clear"));   // once, not after every turn
        Assert.DoesNotContain("Summarise the conversation", sut.Console.Output);
        Assert.Equal(0, sut.Session.Compactions);
    }

    [Fact]
    public async Task Context_below_the_threshold_shows_nothing()
    {
        var sut = Make(new Reader("one"), new Turns((object)new AgentEvent[] { new TurnCompleted(false, 700, 10, LastInputTokens: 700) }), Window(75));

        await sut.Loop.RunAsync(default);

        Assert.DoesNotContain("context window", sut.Console.Output);
        Assert.Equal(700, sut.Usage.InputTokens);   // the turn did run
        Assert.Equal(0, sut.Session.Compactions);
    }

    [Fact]
    public async Task Accepted_compaction_offer_compacts_and_shows_the_result()
    {
        var sut = Make(new Reader("one"), new Turns((object)FullContext()), Window(75), keys: "y");

        await sut.Loop.RunAsync(default);

        Assert.Contains("about 80% of the context window is used", sut.Console.Output);
        Assert.Contains("Summarise the conversation and continue in a fresh session?", sut.Console.Output);
        Assert.Equal(1, sut.Session.Compactions);
        Assert.Contains("Conversation compacted into a fresh session.", sut.Console.Output);
    }

    [Fact]
    public async Task Declined_compaction_offer_leaves_the_session_alone()
    {
        var sut = Make(new Reader("one"), new Turns((object)FullContext()), Window(75), keys: "n");

        await sut.Loop.RunAsync(default);

        Assert.Equal(0, sut.Session.Compactions);
        Assert.Contains("Not compacted. Use /compact later, or /clear.", sut.Console.Output);
    }

    [Fact]
    public async Task Compaction_cancelled_while_summarising_is_reported_and_the_loop_goes_on()
    {
        var sut = Make(new Reader("one", "two"), new Turns(FullContext(), new AgentEvent[] { new TextDelta("second answer") }), Window(75), keys: "y");
        sut.Session.Compact = () => throw new OperationCanceledException();

        await sut.Loop.RunAsync(default);

        Assert.Contains("Compaction cancelled; the session is unchanged.", sut.Console.Output);
        Assert.Equal(["one", "two"], sut.Turns.Inputs);
        Assert.Contains("second answer", sut.Console.Output);
    }

    // ---- the rule above the input ----

    [Fact]
    public async Task Rule_above_the_input_names_model_and_mode_only_without_a_status_bar()
    {
        var plain = Make(new Reader(), new Turns());
        await plain.Loop.RunAsync(default);
        Assert.Contains("-- fake-model · plan --", plain.Console.Output);

        var withBar = Make(new Reader(), new Turns(), statusBar: true);
        await withBar.Loop.RunAsync(default);
        Assert.DoesNotContain("fake-model · plan", withBar.Console.Output);
        Assert.Contains("fake-model", withBar.Bar.ToString());   // the bar carries them instead
    }
}
