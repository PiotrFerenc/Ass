using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Tests.App;

/// <summary>Wording of tool lines, output of failed calls, /output, the line that closes a turn, and notifications.</summary>
public class TurnDisplayTests
{
    private static Dictionary<string, object?> Args(string json) => JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!;

    // ---- labels ----

    [Theory]
    [InlineData("read_file", """{"path":"src/Foo.cs"}""", "Read src/Foo.cs")]
    [InlineData("read_file", """{"path":"src/Foo.cs","offset_line":10,"max_lines":41}""", "Read src/Foo.cs:10-50")]
    [InlineData("read_file", """{"path":"src/Foo.cs","offset_line":10,"max_lines":null}""", "Read src/Foo.cs:10-")]
    [InlineData("read_files", """{"files":[{"path":"a.cs","max_lines":5},{"path":"b.cs"},{"path":"c.cs"},{"path":"d.cs"}]}""", "Read a.cs:1-5, b.cs, c.cs and 1 more")]
    [InlineData("edit_files", """{"edits":[{"path":"a.cs","old_text":"x","new_text":"y"},{"path":"b.cs","old_text":"x","new_text":"y"}]}""", "Edit a.cs, b.cs")]
    [InlineData("grep", """{"pattern":"text","glob":"src/**"}""", "Search \"text\" in src/**")]
    [InlineData("run_shell", """{"command":"dotnet build"}""", "Shell dotnet build")]
    [InlineData("run_shell", """{"command":"ls","working_directory":"src"}""", "Shell ls (in src)")]
    [InlineData("git_status", "{}", "Git status")]
    [InlineData("build_project", "{}", "Build")]
    [InlineData("run_tests", """{"project":"T.csproj","filters":["Name=A"]}""", "Test T.csproj matching Name=A")]
    [InlineData("move_path", """{"source":"a","destination":"b"}""", "Move a to b")]
    [InlineData("delegate_tasks", """{"tasks":[{"task":"x"},{"task":"y"}]}""", "Delegate 2 tasks")]
    [InlineData("read_file", """{"wrong":"a"}""", "read_file(wrong=a)")]
    [InlineData("mcp_thing", """{"q":"a","n":2}""", "mcp_thing(q=a, n=2)")]
    [InlineData("mcp_thing", "{}", "mcp_thing")]
    [InlineData("read_file", """{"path":"a\u001b[2Jb\u0007"}""", "Read a\uFFFD[2Jb\uFFFD")]
    [InlineData("run_shell", """{"command":"echo a\necho \u202Eb"}""", "Shell echo a echo \uFFFDb")]
    [InlineData("mcp\u001b[2J", """{"k\u001b":"v\u009b"}""", "mcp\uFFFD[2J(k\uFFFD=v\uFFFD)")]
    public void Calls_are_worded_for_the_reader(string tool, string args, string expected) =>
        Assert.Equal(expected, StreamingRenderer.Describe(ToolLabels.Describe(tool, Args(args))));

    [Theory]
    [InlineData("a\u001b[31mred\u001b[0m\r\nb\tc", "ared\nb\tc")]
    [InlineData("\u001b]0;title\u0007x\u001b]8;;http://e\u001b\\y", "xy")]
    [InlineData("10%\r20%\rdone\n", "10%\n20%\ndone\n")]
    [InlineData("\u001b]unterminated\nnext\u009b2J\b", "\nnext")]
    public void Output_is_printed_without_escape_sequences(string raw, string expected) => Assert.Equal(expected, TerminalText.Output(raw));

    // ---- a turn ----

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Sink : ISessionStateSink
    {
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
        public void ModeChanged(AgentMode mode) { }
    }

    private sealed class Turn
    {
        public Spectre.Console.Testing.TestConsole Console { get; } = T.Console(width: 120);
        public Clock Clock { get; } = new();
        public ToolOutputLog Log { get; } = new();
        public ConsoleGate Gate { get; } = new();
        public StringWriter Bell { get; } = new();
        public AgentEventRenderer Renderer { get; }
        private int _id;

        public Turn()
        {
            var secrets = new SecretRegistry();
            secrets.Register("hunter2-secret");
            Renderer = new AgentEventRenderer(Console, T.Theme(Console), Gate, new Sink(), new WorkspaceInvalidator(new FakeWorkspace()), Clock, animate: false,
                notifier: new TerminalNotifier(Bell, true, _ => null), outputs: Log, secrets: secrets);
            Renderer.BeginTurn();
        }

        public Turn Call(string tool, string args, string result, bool isError = false)
        {
            var id = $"c{_id++}";
            Renderer.Render(new ToolCallStarted(id, tool, Args(args)));
            Renderer.Render(new ToolCallCompleted(id, tool, result, isError));
            return this;
        }

        public Turn Edit(string path, int added = 1, int removed = 0) =>
            Call("edit_file", $$"""{"path":"{{path}}","old_text":"a","new_text":"b"}""", $"Edited {path} (+{added} -{removed}), lines 1-2.");

        public string[] Lines => Console.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd()).ToArray();

        /// <summary>The lines printed by the end of the turn.</summary>
        public string? Summary(double seconds = 1)
        {
            Clock.Now += TimeSpan.FromSeconds(seconds);
            var before = Lines.Length;
            Renderer.Render(new TurnCompleted(false, null, null));
            return Lines[before..].SingleOrDefault();
        }
    }

    [Fact]
    public void Failed_shell_command_shows_the_end_of_its_output()
    {
        var t = new Turn().Call("run_shell", """{"command":"make"}""", "exit code: 2\n" + string.Join('\n', Enumerable.Range(1, 9).Select(i => $"line {i}")) + "\n\u001b[31mhunter2-secret\u001b[0m\n");
        Assert.Equal(["  x Shell make failed: exit code: 2 0ms", "    line 6", "    line 7", "    line 8", "    line 9", "    ***", "    ... 5 more lines: /output"], t.Lines[1..^1]);   // the last line is about the workspace
    }

    [Theory]
    [InlineData("run_shell", "exit code: 0\nerror: not really", false)]
    [InlineData("run_shell", "exit code: 0 (timed out and killed)\nx", true)]
    [InlineData("build_project", "Build succeeded.", false)]
    [InlineData("build_project", "Build FAILED (exit code 1): 1 error(s), 0 warning(s).\na.cs(1,1): error CS1: x", true)]
    [InlineData("run_tests", "Tests FAILED (exit code 1): failed 1, passed 2, skipped 0, total 3.\nFAILED A.B", true)]
    [InlineData("run_affected_tests", "Affected test run: 2 project(s) for 1 changed file(s).\n\n== A\nAll tests passed: passed 1, failed 0, skipped 0, total 1.\n\n== B\nTests FAILED (exit code 1): failed 1, passed 0, skipped 0, total 1.\nFAILED B.C", true)]
    [InlineData("read_file", "     1  Build FAILED", false)]
    [InlineData("grep", "ERROR [x]: nope", true)]
    public void Failures_that_are_only_in_the_text_are_recognised(string tool, string result, bool failed) =>
        Assert.Equal(failed, ToolOutcome.Of(tool, result, false).Failed);

    [Fact]
    public void Build_report_shows_its_first_lines_because_errors_come_first()
    {
        var o = ToolOutcome.Of("build_project", "Build FAILED (exit code 1): 1 error(s), 9 warning(s).\nerror CS1: x\n" + string.Join('\n', Enumerable.Repeat("warning CS2: y", 9)), false);
        Assert.Equal("error CS1: x", o.Excerpt[0]);
        Assert.Equal((5, 5), (o.Excerpt.Count, o.Hidden));
        var raw = ToolOutcome.Of("build_project", "Build FAILED (exit code 1): 0 error(s), 0 warning(s).\nNo diagnostics could be parsed; end of the raw output:\n1\n2\n3\n4\n5\n6", false);
        Assert.Equal(["2", "3", "4", "5", "6"], raw.Excerpt);
    }

    // ---- /output ----

    private static async Task<string> Output(ToolOutputLog? log, string line)
    {
        var c = T.Console();
        var s = new SessionFake();
        var registry = SlashCommandRegistry.CreateDefault();
        await registry.TryExecuteAsync(line, new SlashContext(c, T.Theme(c), s, null!, null!, registry, default, new SlashServices { Outputs = log }));
        return c.Output;
    }

    [Fact]
    public async Task Output_command_prints_the_nth_last_result_in_full_and_scrubbed()
    {
        var t = new Turn().Call("run_shell", """{"command":"a"}""", "exit code: 0\nfirst hunter2-secret").Call("read_file", """{"path":"b"}""", "second\u001b[2J");
        Assert.Equal("v Read b\nsecond\n", await Output(t.Log, "/output"));
        Assert.Contains("first ***", await Output(t.Log, "/output 2"));
        Assert.Contains("Only the last 2 tool results are kept", await Output(t.Log, "/output 3"));
        foreach (var bad in new[] { "0", "-1", "x", "1 2" }) Assert.Contains("Usage: /output [n]", await Output(t.Log, "/output " + bad));
        Assert.Contains("No tool results yet", await Output(new ToolOutputLog(), "/output"));
        Assert.Contains("No tool results yet", await Output(null, "/output"));
    }

    [Fact]
    public void Output_log_is_bounded_but_keeps_the_newest_result()
    {
        var log = new ToolOutputLog();
        for (var i = 0; i < ToolOutputLog.MaxEntries + 5; i++) log.Add(new("c" + i, false, "x"));
        Assert.Equal(ToolOutputLog.MaxEntries, log.Count);
        log.Add(new("big", false, new string('x', ToolOutputLog.MaxChars + 1)));
        Assert.Equal((1, "big"), (log.Count, log.Get(1)!.Call));
        log.Add(new("small", false, "x"));
        Assert.Equal((1, "small"), (log.Count, log.Get(1)!.Call));
    }

    // ---- summary ----

    private const string Passed = "All tests passed: passed 3, failed 0, skipped 0, total 3.";
    private const string Failed = "Tests FAILED (exit code 1): failed 1, passed 2, skipped 0, total 3.";

    [Fact]
    public void Summary_counts_files_lines_tests_and_time() =>
        Assert.Equal("4 files +82 -13 - tests OK - 1m20s", new Turn().Edit("a.cs", 80, 10).Edit("./b.cs", 0, 3)
            .Call("edit_files", """{"edits":[{"path":"c.cs","old_text":"","new_text":""},{"path":"d.cs","old_text":"","new_text":""}]}""", "Edited 2 files with 2 edits:\n  c.cs (+1 -0), lines 1-2\n  d.cs (+1 -0), lines 1-2")
            .Call("run_tests", "{}", Passed).Summary(80));

    [Fact]
    public void Short_turn_without_a_change_has_no_summary_and_a_long_one_shows_its_time()
    {
        Assert.Null(new Turn().Call("read_file", """{"path":"a"}""", "x").Call("run_tests", "{}", Passed).Summary());
        Assert.Equal("12.0s", new Turn().Summary(12));
    }

    [Fact]
    public void Failed_and_rejected_edits_are_no_changes() =>
        Assert.Null(new Turn().Call("edit_file", """{"path":"a"}""", "ERROR [edit.no_match]: x").Call("write_file", """{"path":"a"}""", "Rejected by the user.").Summary());

    [Fact]
    public void Line_counts_are_left_out_when_they_are_not_known_or_would_not_add_up()
    {
        Assert.Equal("2 files - 1.0s", new Turn().Edit("a.cs").Call("write_file", """{"path":"b.cs","content":"x"}""", "Wrote 1 characters to b.cs.").Summary());
        Assert.Equal("1 file - 1.0s", new Turn().Edit("a.cs").Edit("a.cs").Summary());
        Assert.Equal("2 files - 1.0s", new Turn().Call("apply_refactoring", """{"preview_ids":["1"]}""", "Applied. Changed files: a.cs, b.cs").Summary());
    }

    [Fact]
    public void Moved_file_counts_once_and_a_directory_makes_the_count_a_minimum()
    {
        Assert.Equal("1 file - 1.0s", new Turn().Edit("a.cs").Call("move_path", """{"source":"a.cs","destination":"b.cs"}""", "Moved file a.cs to b.cs.").Summary());
        Assert.Equal("1+ files - 1.0s", new Turn().Edit("a.cs").Call("delete_path", """{"path":"d","recursive":true}""", "Deleted directory d (5 files, 1 KB).").Summary());
        Assert.Equal("files changed - 1.0s", new Turn().Call("delete_paths", """{"paths":["d"]}""", "Deleted 1 entry (5 files, 1 KB).").Summary());
        Assert.Equal("2 files - 1.0s", new Turn().Call("delete_paths", """{"paths":["d","e"]}""", "Deleted 2 entries (2 files, 1 KB).").Summary());
    }

    [Fact]
    public void Tests_are_only_called_ok_when_they_passed_after_the_last_change()
    {
        Assert.Equal("1 file +1 -0 - 1.0s", new Turn().Call("run_tests", "{}", Passed).Edit("a.cs").Summary());
        Assert.Equal("1 file +1 -0 - 1.0s", new Turn().Edit("a.cs").Call("run_tests", "{}", Passed).Call("run_shell", """{"command":"sed -i s/a/b/ a.cs"}""", "exit code: 0\n").Summary());
        Assert.Equal("1 file +1 -0 - 1.0s", new Turn().Edit("a.cs").Call("run_tests", "{}", Passed).Call("mcp_write", "{}", "ok").Summary());
        Assert.Equal("1 file +1 -0 - 1.0s", new Turn().Edit("a.cs").Call("run_tests", "{}", "No test matches the filter; nothing was run.").Summary());
        Assert.Equal("1 file +1 -0 - 1.0s", new Turn().Edit("a.cs").Call("run_shell", """{"command":"dotnet test"}""", "exit code: 0\nPassed!").Summary());
        Assert.Equal("1 file +1 -0 - tests OK - 1.0s", new Turn().Edit("a.cs").Call("run_tests", "{}", Passed).Call("git_status", "{}", "x").Call("run_shell", """{"command":"git diff"}""", "exit code: 0\n").Summary());
    }

    [Fact]
    public void A_failed_run_counts_until_the_same_or_all_tests_pass()
    {
        const string a = """{"project":"A"}""", b = """{"project":"B"}""";
        Assert.EndsWith("tests FAILED - 1.0s", new Turn().Edit("a.cs").Call("run_tests", a, Failed).Call("run_tests", b, Passed).Summary());
        Assert.EndsWith("tests OK - 1.0s", new Turn().Edit("a.cs").Call("run_tests", a, Failed).Call("run_tests", a, Passed).Summary());
        Assert.EndsWith("tests OK - 1.0s", new Turn().Edit("a.cs").Call("run_tests", a, Failed).Call("run_tests", "{}", Passed).Summary());
    }

    [Fact]
    public void A_test_run_that_overlapped_an_edit_proves_nothing()
    {
        var t = new Turn();
        t.Renderer.Render(new ToolCallStarted("t", "run_tests", Args("{}")));
        t.Edit("a.cs");
        t.Renderer.Render(new ToolCallCompleted("t", "run_tests", Passed, false));
        Assert.Equal("1 file +1 -0 - 1.0s", t.Summary());
    }

    // ---- notifications ----

    private static string Notified(bool interactive = true, bool enabled = true, params (string, string)[] env)
    {
        var o = new StringWriter();
        new TerminalNotifier(o, interactive, n => env.FirstOrDefault(e => e.Item1 == n).Item2) { Enabled = enabled }.TurnEnded();
        return o.ToString();
    }

    [Fact]
    public void Notification_is_a_bell_and_osc_9_only_in_terminals_known_to_have_it()
    {
        Assert.Equal("\a", Notified());
        Assert.Equal("\a", Notified(env: ("TERM_PROGRAM", "vscode")));
        Assert.Equal("\a\u001b]9;Ass has finished the turn\u001b\\", Notified(env: ("TERM_PROGRAM", "WezTerm")));
        Assert.Contains("]9;", Notified(env: ("KITTY_WINDOW_ID", "1")));
        Assert.Equal("\a", Notified(env: [("KITTY_WINDOW_ID", "1"), ("TMUX", "x")]));
        Assert.Equal("", Notified(interactive: false));
        Assert.Equal("", Notified(enabled: false));
    }

    [Fact]
    public async Task Approval_prompt_rings_when_it_opens_and_a_long_turn_when_it_ends()
    {
        var t = new Turn();
        (await t.Gate.EnterPromptAsync(default)).Dispose();   // the event may only be rendered after the answer
        Assert.Equal("\a", t.Bell.ToString());

        t.Clock.Now += TimeSpan.FromSeconds(30);
        t.Renderer.Render(new ApprovalResolved("r", "run_shell", Ass.Agent.Runtime.ApprovalDecision.Approve));
        t.Clock.Now += TimeSpan.FromSeconds(2);
        t.Renderer.EndTurn();
        Assert.Equal("\a", t.Bell.ToString());   // the user answered two seconds ago: they are here

        t.Renderer.BeginTurn();
        t.Clock.Now += TimeSpan.FromSeconds(10);
        t.Renderer.EndTurn();
        t.Renderer.EndTurn();
        Assert.Equal("\a\a", t.Bell.ToString());

        t.Renderer.BeginTurn();
        t.Clock.Now += TimeSpan.FromSeconds(60);
        t.Renderer.Render(new TurnCompleted(true, null, null));
        t.Renderer.EndTurn();
        Assert.Equal("\a\a", t.Bell.ToString());   // the user cancelled it
    }
}
