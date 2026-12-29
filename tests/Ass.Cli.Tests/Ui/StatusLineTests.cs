using System.Text.RegularExpressions;
using Ass.Agent.Runtime;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

/// <summary>What the bar shows, what it drops, and that it survives a resize without disturbing the rows above it.</summary>
public class StatusLineTests
{
    /// <summary>The part of a terminal these tests need: cursor, scroll region, erasing, and a resize in the two ways terminals do it.</summary>
    private sealed class Screen(int height, int width) : StringWriter
    {
        private List<char[]> _rows = Enumerable.Range(0, height).Select(_ => Blank(width)).ToList();
        private int _top, _bottom = height - 1, _savedRow, _savedCol;
        public int Height { get; private set; } = height;
        public int Width { get; private set; } = width;
        public int Row { get; private set; }
        public int Col { get; private set; }

        private static char[] Blank(int w) => Enumerable.Repeat(' ', w).ToArray();
        public string this[int row] => new string(_rows[row]).TrimEnd();
        public string[] Rows => Enumerable.Range(0, Height).Select(r => this[r]).ToArray();

        public override void Write(char value) => Write(value.ToString());
        public override void Write(string? s)
        {
            for (var i = 0; i < s!.Length; i++)
            {
                if (s[i] == '\u001b')
                {
                    var m = Regex.Match(s[i..], @"^\u001b(?:([78D])|\[([\d;]*)([A-Za-z]))");
                    Assert.True(m.Success, "unknown sequence");
                    i += m.Length - 1;
                    if (m.Groups[1].Success) Escape(m.Groups[1].Value[0]); else Csi(m.Groups[3].Value[0], m.Groups[2].Value.Split(';'));
                }
                else if (s[i] == '\r') Col = 0;
                else if (s[i] == '\n') { Index(); Col = 0; }
                else { _rows[Row][Math.Min(Col, Width - 1)] = s[i]; Col = Math.Min(Col + 1, Width - 1); }
            }
        }

        private void Escape(char c)
        {
            if (c == '7') (_savedRow, _savedCol) = (Row, Col);
            else if (c == '8') (Row, Col) = (Math.Min(_savedRow, Height - 1), Math.Min(_savedCol, Width - 1));
            else Index();
        }

        private void Csi(char c, string[] args)
        {
            int N(int i, int none) => i < args.Length && args[i].Length > 0 ? int.Parse(args[i]) : none;
            switch (c)
            {
                case 'r': (_top, _bottom, Row, Col) = (N(0, 1) - 1, N(1, Height) - 1, 0, 0); break;
                case 'H': (Row, Col) = (N(0, 1) - 1, N(1, 1) - 1); break;
                case 'A': Row = Math.Max(0, Row - N(0, 1)); break;
                case 'B': Row = Math.Min(Height - 1, Row + N(0, 1)); break;
                case 'K': _rows[Row] = Blank(Width); break;
                case 'J': Array.Fill(_rows[Row], ' ', Col, Width - Col); for (var r = Row + 1; r < Height; r++) _rows[r] = Blank(Width); break;
                case 'm': break;
                default: Assert.Fail($"unexpected CSI {c}"); break;
            }
        }

        private void Index()
        {
            if (Row != _bottom) { Row = Math.Min(Row + 1, Height - 1); return; }
            _rows.RemoveAt(_top);
            _rows.Insert(_bottom, Blank(Width));
        }

        /// <summary>New rows appear below the content, or (<paramref name="keepBottom"/>) above it; shrinking keeps the cursor on screen.</summary>
        public void Resize(int height, int width, bool keepBottom)
        {
            while (_rows.Count > height)
            {
                if (keepBottom || Row == _rows.Count - 1) { _rows.RemoveAt(0); Row = Math.Max(0, Row - 1); }
                else _rows.RemoveAt(_rows.Count - 1);
            }
            while (_rows.Count < height)
            {
                if (keepBottom) { _rows.Insert(0, Blank(width)); Row++; }
                else _rows.Add(Blank(width));
            }
            _rows = _rows.Select(r => new string(r).PadRight(width)[..width].ToCharArray()).ToList();
            (Height, Width, _top, _bottom, Col) = (height, width, 0, height - 1, Math.Min(Col, width - 1));
        }
    }

    private static (StatusLine Line, Screen Screen, SessionFake Session, ConsoleGate Gate) OnScreen(int height = 24, int width = 80, string workspace = "/w/proj")
    {
        var screen = new Screen(height, width);
        var session = new SessionFake();
        var gate = new ConsoleGate();
        var bar = new StatusBar(screen, new Theme(true, false), true, () => screen.Height, () => screen.Width);
        bar.Enable();
        var line = new StatusLine(bar, session, gate, workspace);   // not Line.Enable(): the tests tick themselves
        line.Paint();
        return (line, screen, session, gate);
    }

    private static string Bar(int width, StatusBarContent content)
    {
        var screen = new Screen(24, width);
        var bar = new StatusBar(screen, new Theme(false, false), true, () => 24, () => width);
        bar.Enable();
        bar.Render(content);
        return screen[23];
    }

    [Fact]
    public void Everything_is_shown_on_a_wide_terminal()
    {
        var bar = Bar(140, new("gpt-x", AgentMode.Execute, "/w/proj", "12.4k/3.1k tok", 42, false, "main", 3, 7));
        Assert.Matches(@"^ EXECUTE  gpt-x +ctx 42%  -  todo 3/7  -  12\.4k/3\.1k tok  -  proj  -  main  -  /help$", bar);
    }

    [Fact]
    public void Parts_are_dropped_in_a_fixed_order_and_the_context_goes_last()
    {
        var content = new StatusBarContent("a-model-with-a-long-name", AgentMode.Plan, "/w/project-dir", "12.4k/3.1k tok", 42, false, "feature/x", 3, 7);
        var parts = new[] { "/help", "feature/x", "project-dir", "todo 3/7", "12.4k/3.1k tok", "ctx 42%" };
        var before = -1;
        for (var width = 140; width >= 20; width--)
        {
            var bar = Bar(width, content);
            Assert.True(bar.Length <= width);
            var gone = parts.TakeWhile(p => !bar.Contains(p)).Count();
            Assert.All(parts[gone..], p => Assert.Contains(p, bar));   // nothing is missing out of turn
            Assert.True(gone >= before, $"width {width}");
            before = gone;
        }
        Assert.Equal(parts.Length, before);
        Assert.Contains("12.4k/3.1k tok", Bar(60, content));
        Assert.DoesNotContain("/help", Bar(60, content));
    }

    [Fact]
    public void Control_characters_in_a_name_do_not_reach_the_terminal() =>
        Assert.DoesNotContain('\u001b', Bar(120, new("m\u001b[2J", AgentMode.Plan, "/w/a\u001b]0;x", Branch: "b\n")));   // the screen fails on an unknown sequence

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    [InlineData(80, true)]
    public void Context_is_highlighted_near_the_compaction_threshold(int percent, bool high)
    {
        var usage = new SessionUsage();
        Assert.Null(usage.ContextPercent);
        usage.Configure(new AssSettings { MaxContextWindowTokens = 1000, CompactionThresholdPercent = 75 });
        Assert.Null(usage.ContextPercent);   // no call yet: unknown, not 0%
        usage.Add(5000, 10, lastCallInput: percent * 10);
        Assert.Equal((percent, high), (usage.ContextPercent!.Value, usage.ContextNearLimit));

        var o = new StringWriter();
        var bar = new StatusBar(o, new Theme(true, true), true, () => 24, () => 100);
        bar.Enable();
        bar.Render(new("m", AgentMode.Plan, "/w", null, usage.ContextPercent, usage.ContextNearLimit));
        Assert.Equal(high, o.ToString().Contains($"{StatusBar.DarkBarWarn.R};{StatusBar.DarkBarWarn.G};{StatusBar.DarkBarWarn.B}mctx {percent}%"));
        usage.Reset();
        Assert.Null(usage.ContextPercent);
    }

    [Fact]
    public void A_changed_state_is_painted_by_the_next_tick_and_an_unchanged_one_is_not()
    {
        var (line, screen, session, gate) = OnScreen();
        Assert.Contains("PLAN", screen[23]);
        session.Mode = AgentMode.Execute;
        session.Model = "other";
        session.Todos = [new("a", TodoStatus.Done), new("b", TodoStatus.Pending)];
        using (gate.Enter()) line.Tick();   // somebody is writing: not now
        Assert.Contains("PLAN", screen[23]);
        var version = gate.Version;
        line.Tick();
        Assert.Matches(@"EXECUTE  other .*todo 1/2", screen[23]);
        Assert.Equal(version, gate.Version);   // not a write as far as the owner of the spinner line is concerned

        screen.Write("\u001b[24;1H\u001b[2K");
        line.Tick();
        Assert.Equal("", screen[23]);
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(30, false)]
    [InlineData(15, true)]
    [InlineData(15, false)]
    [InlineData(9, false)]
    public void After_a_resize_there_is_one_bar_on_the_last_row_and_the_input_line_is_intact(int height, bool keepBottom)
    {
        var (line, screen, _, _) = OnScreen(20, 80);
        for (var i = 0; i < 30; i++) screen.Write($"output {i}\n");
        screen.Write("> hello world");
        screen.Write("\r\u001b[1B\u001b[1A> hel");   // the cursor is in the middle of the line
        screen.Resize(height, 60, keepBottom);
        line.Tick();

        Assert.Contains("PLAN", screen[height - 1]);
        Assert.Equal("", screen[height - 2]);
        Assert.Single(screen.Rows, r => r.Contains("PLAN"));
        Assert.Equal("> hello world", screen[screen.Row]);
        Assert.Equal("output 29", screen[screen.Row - 1]);
        Assert.Equal(5, screen.Col);
        Assert.True(screen.Row <= height - 3);

        for (var i = 0; i < 40; i++) screen.Write($"\nmore {i}");   // and output still scrolls above the bar
        Assert.Contains("PLAN", screen[height - 1]);
        Assert.Equal("more 39", screen[height - 3]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Below_the_minimum_height_the_bar_disappears_and_comes_back(bool keepBottom)
    {
        var (line, screen, _, _) = OnScreen(20, 80);
        screen.Write("> text");
        screen.Resize(6, 80, keepBottom);
        line.Tick();
        Assert.False(line.IsEnabled);
        Assert.DoesNotContain(screen.Rows, r => r.Contains("PLAN"));
        Assert.Equal("> text", screen[screen.Row]);
        for (var i = 0; i < 10; i++) screen.Write($"\nrow {i}");
        Assert.Equal("row 9", screen[5]);   // the whole screen scrolls

        screen.Resize(12, 80, keepBottom);
        line.Tick();
        Assert.True(line.IsEnabled);
        Assert.Contains("PLAN", screen[11]);
        Assert.Equal("row 9", screen[screen.Row]);
        Assert.True(screen.Row <= 9);
    }

    [Fact]
    public void A_bar_that_had_no_room_at_the_start_appears_when_the_terminal_grows()
    {
        var (line, screen, _, _) = OnScreen(5, 80);
        Assert.False(line.IsEnabled);
        screen.Write("a\nb");
        screen.Resize(10, 80, false);
        line.Tick();
        Assert.Contains("PLAN", screen[9]);
        Assert.Equal(["a", "b"], screen.Rows[..2]);
    }

    // ---- branch ----

    [Fact]
    public void Branch_is_read_from_a_repository_a_worktree_and_a_detached_head()
    {
        var root = Directory.CreateTempSubdirectory("ass-head-").FullName;
        try
        {
            var repo = Directory.CreateDirectory(Path.Combine(root, "repo", "src")).Parent!.FullName;
            Assert.Null(GitHead.Read(Path.Combine(root, "missing")));
            var git = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
            Assert.Null(GitHead.Read(repo));   // no HEAD
            File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/feature/x\n");
            Assert.Equal("feature/x", GitHead.Read(repo));
            Assert.Equal("feature/x", GitHead.Read(Path.Combine(repo, "src")));
            File.WriteAllText(Path.Combine(git, "HEAD"), "0123456789abcdef0123456789abcdef01234567\n");
            Assert.Equal("@0123456", GitHead.Read(repo));

            var own = Directory.CreateDirectory(Path.Combine(git, "worktrees", "wt")).FullName;
            File.WriteAllText(Path.Combine(own, "HEAD"), "ref: refs/heads/other\n");
            var tree = Directory.CreateDirectory(Path.Combine(root, "wt")).FullName;
            File.WriteAllText(Path.Combine(tree, ".git"), $"gitdir: {own}\n");
            Assert.Equal("other", GitHead.Read(tree));
            File.WriteAllText(Path.Combine(tree, ".git"), "gitdir: ../repo/.git/worktrees/wt\n");
            Assert.Equal("other", GitHead.Read(tree));

            var (line, screen, _, _) = OnScreen(workspace: tree);
            line.Tick();
            Assert.Contains("wt  -  other", screen[23]);
        }
        finally { Directory.Delete(root, true); }
    }

    // ---- during a turn ----

    private sealed class Sink(SessionFake session) : ISessionStateSink
    {
        public void TodosChanged(IReadOnlyList<TodoItem> todos) => session.Todos = todos;
        public void ModeChanged(AgentMode mode) => session.Mode = mode;
    }

    [Fact]
    public void Mode_todos_and_usage_reach_the_bar_during_the_turn_and_a_repaint_keeps_the_spinner_and_the_group()
    {
        var c = T.Console();
        var gate = new ConsoleGate();
        var session = new SessionFake();
        var usage = new SessionUsage();
        var screen = new Screen(24, 100);
        var bar = new StatusBar(screen, new Theme(false, false), true, () => 24, () => 100);
        bar.Enable();
        var line = new StatusLine(bar, session, gate, "/w", usage);
        var r = new AgentEventRenderer(c, T.Theme(c), gate, new Sink(session), new WorkspaceInvalidator(new FakeWorkspace()), null, usage, true, line, session);
        r.BeginTurn();
        r.Render(new ModeChanged("execute"));
        Assert.Contains("EXECUTE", screen[23]);
        r.Render(new TodoUpdated([new(1, "a", true), new(2, "b", false)]));
        Assert.Contains("todo 1/2", screen[23]);

        for (var i = 0; i < 3; i++)
        {
            r.Render(new ToolCallStarted("c" + i, "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }));
            line.Refresh();
            r.Render(new ToolCallCompleted("c" + i, "read_file", "ok", false));
            line.Refresh();
        }
        Assert.Contains("Read x3", c.Output);
        var mark = c.Output.Length;
        line.Refresh();
        r.Render(new TurnCompleted(false, 1200, 34));
        Assert.StartsWith("\r\u001b[2K", c.Output[mark..]);   // the thinking line was still ours to erase
        Assert.Contains("1.2k/34 tok", screen[23]);
        r.EndTurn();
    }
}
