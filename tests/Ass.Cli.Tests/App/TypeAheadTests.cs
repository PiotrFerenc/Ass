using System.Collections.Concurrent;
using Ass.Cli.Adapters;
using Ass.Cli.Ui;
using Xunit;

namespace Ass.Cli.Tests.App;

public sealed class TypeAheadTests
{
    /// <summary>A keyboard: reads block until a key is pressed.</summary>
    private sealed class Keyboard
    {
        private readonly BlockingCollection<ConsoleKeyInfo> _keys = [];
        public HandoffKeySource Source { get; }
        public Keyboard() => Source = new HandoffKeySource(() => _keys.Take(), () => _keys.Count > 0);
        public void Press(ConsoleKey key, char c = '\0', bool ctrl = false) => _keys.Add(new ConsoleKeyInfo(c, key, false, false, ctrl));
        public void Type(string text) { foreach (var c in text) Press(ConsoleKey.None, c); }
    }

    private readonly Keyboard _keyboard = new();
    private readonly ConsoleGate _gate = new();
    private readonly TurnCancellation _cancellation = new();
    private readonly TypeAhead _typing;

    public TypeAheadTests() => _typing = new TypeAhead(_keyboard.Source, _gate, _cancellation);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private async Task Enter()
    {
        await Until(() => !_keyboard.Source.KeyAvailable);
        await Task.Delay(30);   // Enter in the same burst as the text would be a paste
        _keyboard.Press(ConsoleKey.Enter, '\r');
    }

    [Fact]
    public async Task A_line_is_queued_and_the_rest_stays_a_draft()
    {
        _typing.Begin();
        _keyboard.Type("first");
        await Until(() => _typing.Typed?.Draft == "first");
        await Enter();
        await Until(() => _typing.Typed is { Queued: 1, Draft: "" });
        _keyboard.Type("rest");
        await Until(() => _typing.Typed?.Draft == "rest");
        await _typing.EndAsync();
        Assert.Null(_typing.Typed);
        Assert.Equal("first", _typing.TakeNext());
        Assert.Null(_typing.TakeNext());
        Assert.Equal("rest", _typing.TakeDraft());
        Assert.Equal("", _typing.TakeDraft());
    }

    [Fact]
    public async Task Escape_cancels_the_turn_but_never_asks_for_an_exit()
    {
        using var turn = _cancellation.BeginTurn();
        _typing.Begin();
        _keyboard.Press(ConsoleKey.Escape, '\x1b');
        await Until(() => turn.Token.IsCancellationRequested);
        _keyboard.Press(ConsoleKey.Escape, '\x1b');
        await Until(() => !_keyboard.Source.KeyAvailable);
        await _typing.EndAsync();
        Assert.False(_cancellation.ExitToken.IsCancellationRequested);
    }

    [Fact]
    public async Task After_a_cancelled_turn_queued_messages_become_unsent_text()
    {
        _typing.Begin();
        _keyboard.Type("one");
        await Until(() => _typing.Typed?.Draft == "one");
        await Enter();
        await Until(() => _typing.Typed is { Queued: 1 });
        _keyboard.Type("two");
        await Until(() => _typing.Typed?.Draft == "two");
        _typing.Unqueue();
        await _typing.EndAsync();
        Assert.Null(_typing.TakeNext());
        Assert.Equal("one\ntwo", _typing.TakeDraft());
    }

    [Fact]
    public async Task A_prompt_waits_for_a_pause_in_typing_and_then_gets_the_keys()
    {
        _typing.Begin();
        _keyboard.Type("yes and");
        await Until(() => _typing.Typed?.Draft == "yes and");
        var prompt = _gate.EnterPromptAsync(CancellationToken.None);
        Assert.False(prompt.IsCompleted);
        _keyboard.Type(" y");   // must not answer the prompt
        await Until(() => _typing.Typed?.Draft == "yes and y");
        using (await prompt.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            var answer = Task.Run(() => _keyboard.Source.ReadKey());
            await Task.Delay(50);
            _keyboard.Press(ConsoleKey.N, 'n');
            Assert.Equal('n', (await answer.WaitAsync(TimeSpan.FromSeconds(5))).KeyChar);
        }
        _keyboard.Type("!");
        await Until(() => _typing.Typed?.Draft == "yes and y!");
        await _typing.EndAsync();
    }

    [Fact]
    public async Task A_read_in_flight_at_the_end_is_answered_to_the_line_editor_which_starts_with_the_draft()
    {
        _typing.Begin();
        _keyboard.Type("ab");
        await Until(() => _typing.Typed?.Draft == "ab");
        await Task.Delay(50);
        await _typing.EndAsync();
        var editor = new LineEditor(_keyboard.Source, new StringWriter()) { InitialText = _typing.TakeDraft() };
        var line = Task.Run(() => editor.ReadLine("> "));
        _keyboard.Type("c");
        _keyboard.Press(ConsoleKey.Enter, '\r');
        Assert.Equal("abc", await line.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(editor.InitialText);
    }

    [Fact]
    public void The_bar_shows_the_queue_and_the_end_of_a_long_draft_in_the_row_above()
    {
        var output = new StringWriter();
        var bar = new StatusBar(output, new Theme(false, true), true, () => 24, () => 30);
        bar.Enable();
        var content = new StatusBarContent("m", AgentMode.Plan, "/w");
        output.GetStringBuilder().Clear();
        bar.Render(content with { Typed = new TypedText(new string('a', 50) + "END", 2) });
        Assert.Contains("\x1b[23;1H\x1b[2K\x1b[2m2 queued", output.ToString());
        Assert.Contains("› …", output.ToString());
        Assert.Contains("aEND\x1b", output.ToString());
        output.GetStringBuilder().Clear();
        bar.Render(content);
        Assert.Contains("\x1b[23;1H\x1b[2K", output.ToString());   // erased once
        output.GetStringBuilder().Clear();
        bar.Render(content);
        Assert.DoesNotContain("\x1b[23;1H", output.ToString());
    }
}
