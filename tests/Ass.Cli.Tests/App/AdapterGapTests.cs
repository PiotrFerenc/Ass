using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Serilog.Core;
using Serilog.Events;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Tests.App;

/// <summary>Error paths and less common events of the adapters around the agent.</summary>
public class AdapterGapTests
{
    // ---- model-backed helpers: lessons and commit messages ----

    /// <summary>Chat client whose single answer is scripted; records what it was asked.</summary>
    private sealed class ScriptedClient(Func<CancellationToken, string> answer) : IChatClient
    {
        public List<ChatMessage> Asked { get; } = [];
        public bool Disposed { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Asked.AddRange(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(cancellationToken))));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Disposed = true;
    }

    private sealed class ClientFactory(Result<IChatClient> result) : IChatClientFactory
    {
        public Result<IChatClient> Create(AssSettings settings) => result;
    }

    private static readonly FakeSettings Settings = new(new AssSettings { Model = "m" });

    private static Lesson Stored(string id) =>
        new(id, "Title of " + id, LessonKind.Practice, "when", "Rule of " + id, null, [], [], DateTimeOffset.UnixEpoch, null, 0, 0, false);

    [Fact]
    public async Task Lesson_learner_sends_scrubbed_journal_and_diff_and_returns_the_parsed_proposal()
    {
        var client = new ScriptedClient(_ => """
            Here you go:
            {"lessons":[{"title":"Run tests per project","kind":"antipattern","rule":"Do not run the whole solution","tags":["tests"]}],
             "ratings":[{"id":"known","verdict":"helped","note":"used"},{"id":"stranger","verdict":"misled"}]}
            """);
        var secrets = new SecretRegistry();
        secrets.Register("tenant-secret-42");
        var sut = new ModelLessonLearner(new ClientFactory(Result<IChatClient>.Ok(client)), Settings, secrets);

        var result = await sut.ProposeAsync(
            "USER: call with tenant-secret-42 and password=hunter2222", "+++ b/a.cs\n+var apiKey: abcd1234 tenant-secret-42",
            [Stored("old")], [Stored("known")], default);

        Assert.True(result.IsSuccess, result.Error?.ToString());
        var draft = Assert.Single(result.Value.Drafts);
        Assert.Equal(("Run tests per project", LessonKind.Antipattern), (draft.Title, draft.Kind));
        var rating = Assert.Single(result.Value.Ratings);   // only lessons that were shown in this session can be rated
        Assert.Equal(("known", LessonVerdict.Helped, "used"), (rating.LessonId, rating.Verdict, rating.Note));

        Assert.Equal([ChatRole.System, ChatRole.User], client.Asked.Select(m => m.Role));
        var prompt = client.Asked[1].Text;
        Assert.Contains("old: Title of old", prompt);
        Assert.Contains("known: Title of known - Rule of known", prompt);
        Assert.Contains("<journal>", prompt);
        Assert.Contains("password=***", prompt);
        Assert.Contains("apiKey: ***", prompt);
        Assert.DoesNotContain("tenant-secret-42", prompt);
        Assert.DoesNotContain("hunter2222", prompt);
        Assert.DoesNotContain("abcd1234", prompt);
        Assert.True(client.Disposed);
    }

    [Fact]
    public async Task Lesson_learner_passes_on_why_no_client_could_be_made()
    {
        var sut = new ModelLessonLearner(new ClientFactory(Result<IChatClient>.Fail("provider.unconfigured", "no model configured")), Settings);

        var result = await sut.ProposeAsync("journal", null, [], [], default);

        Assert.Equal(Error.Of("provider.unconfigured", "no model configured"), result.Error);
    }

    [Theory]
    [InlineData("I could not find any lessons, sorry.")]
    [InlineData("{ \"lessons\": [ oops ] }")]     // looks like JSON but is not
    [InlineData("")]
    public async Task Lesson_learner_reports_an_answer_that_is_not_lessons_json(string reply)
    {
        var sut = new ModelLessonLearner(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(_ => reply))), Settings);

        var result = await sut.ProposeAsync("journal", null, [], [], default);

        Assert.Equal("learn.unparseable", result.Error!.Code);
        Assert.Contains("try /learn again", result.Error.Message);
    }

    [Fact]
    public async Task Lesson_learner_turns_a_provider_failure_into_an_error_result()
    {
        var sut = new ModelLessonLearner(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(_ => throw new HttpRequestException("502 from gateway")))), Settings);

        var result = await sut.ProposeAsync("journal", null, [], [], default);

        Assert.Equal(Error.Of("learn.failed", "502 from gateway"), result.Error);
    }

    [Fact]
    public async Task Lesson_learner_reports_a_timeout_of_the_model_when_the_user_did_not_cancel()
    {
        var sut = new ModelLessonLearner(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(_ => throw new OperationCanceledException()))), Settings);

        var result = await sut.ProposeAsync("journal", null, [], [], default);

        Assert.Equal(Error.Of("learn.failed", "The model took too long to answer."), result.Error);
    }

    [Fact]
    public async Task Lesson_learner_lets_the_users_cancellation_through()
    {
        using var cts = new CancellationTokenSource();
        var sut = new ModelLessonLearner(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(ct =>
        {
            cts.Cancel();   // Ctrl+C while the model is answering
            ct.ThrowIfCancellationRequested();
            return "";
        }))), Settings);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ProposeAsync("journal", null, [], [], cts.Token));
    }

    [Fact]
    public async Task Commit_message_generator_falls_back_to_no_suggestion_when_the_provider_fails_or_is_missing()
    {
        IReadOnlyList<GitStatusEntry> entries = [new("a.cs", "M")];
        var failing = new ModelCommitMessageGenerator(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(_ => throw new HttpRequestException("boom")))), Settings);
        var slow = new ModelCommitMessageGenerator(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(_ => throw new OperationCanceledException()))), Settings);
        var missing = new ModelCommitMessageGenerator(new ClientFactory(Result<IChatClient>.Fail("x", "no model")), Settings);

        Assert.Null(await failing.GenerateAsync("diff", entries, default));
        Assert.Null(await slow.GenerateAsync("diff", entries, default));
        Assert.Null(await missing.GenerateAsync("diff", entries, default));
    }

    [Fact]
    public async Task Commit_message_generator_lets_the_users_cancellation_through()
    {
        using var cts = new CancellationTokenSource();
        var sut = new ModelCommitMessageGenerator(new ClientFactory(Result<IChatClient>.Ok(new ScriptedClient(ct =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return "";
        }))), Settings);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.GenerateAsync("diff", [new GitStatusEntry("a.cs", "M")], cts.Token));
    }

    // ---- console gate ----

    [Fact]
    public void Gate_refuses_a_background_tick_while_someone_writes_and_admits_it_afterwards()
    {
        var gate = new ConsoleGate();
        var writer = gate.Enter();
        var before = gate.Version;

        Assert.Null(gate.TryEnter());
        Assert.Equal(before, gate.Version);   // a refused entry is no write

        writer.Dispose();
        writer.Dispose();                     // releasing twice must not admit two writers
        using (var tick = gate.TryEnter())
        {
            Assert.NotNull(tick);
            Assert.Equal(before + 1, gate.Version);
            Assert.Null(gate.TryEnter());
        }
        using var again = gate.TryEnter();
        Assert.NotNull(again);
    }

    // ---- event renderer ----

    private sealed class Sink : ISessionStateSink
    {
        public int TodoUpdates { get; private set; }
        public void TodosChanged(IReadOnlyList<TodoItem> todos) => TodoUpdates++;
        public void ModeChanged(AgentMode mode) { }
    }

    private static (AgentEventRenderer R, Spectre.Console.Testing.TestConsole C, Sink S) Renderer(bool animate = false)
    {
        var c = T.Console(width: 200);
        var sink = new Sink();
        var r = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), sink, new WorkspaceInvalidator(new FakeWorkspace()), null, null, animate);
        r.BeginTurn();
        return (r, c, sink);
    }

    [Fact]
    public void Recalled_lessons_rejections_and_the_verification_request_are_each_shown_as_a_line()
    {
        var (r, c, _) = Renderer();
        r.Render(new LessonsRecalled(["Run tests per project", "Never edit generated files"]));
        r.Render(new ApprovalResolved("q1", "run_shell", AgentDecision.Reject));
        r.Render(new ApprovalResolved("q2", "edit_file", AgentDecision.Approve));
        r.Render(new VerificationRequested(["edit_file"]));

        var lines = c.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, lines.Length);   // an approved call gets no line of its own
        Assert.Equal("- recalled 2 lesson(s): Run tests per project; Never edit generated files", lines[0]);
        Assert.Equal("x run_shell rejected", lines[1]);
        Assert.Equal("edits not verified: asking the agent to build/test before finishing", lines[2]);
    }

    [Fact]
    public void Todo_list_repeated_without_a_change_is_not_printed_again()
    {
        var (r, c, sink) = Renderer();
        IReadOnlyList<TodoItemInfo> todos = [new(1, "write tests", false), new(2, "ship", false)];
        r.Render(new TodoUpdated(todos));
        var afterFirst = c.Output;

        r.Render(new TodoUpdated(todos));

        Assert.Contains("write tests", afterFirst);
        Assert.Equal(afterFirst, c.Output);
        Assert.Equal(2, sink.TodoUpdates);   // the session still learns about it
    }

    [Fact]
    public void Todo_list_with_several_changes_at_once_is_printed_in_full()
    {
        var (r, c, _) = Renderer();
        r.Render(new TodoUpdated([new(1, "write tests", false), new(2, "ship", false), new(3, "announce", false)]));
        var afterFirst = c.Output.Length;

        r.Render(new TodoUpdated([new(1, "write tests", true), new(2, "ship", true), new(3, "announce", false)]));

        var second = c.Output[afterFirst..];
        Assert.Contains("Todos 2/3", second);
        Assert.Contains("write tests", second);
        Assert.Contains("ship", second);
        Assert.Contains("announce", second);   // the untouched item too: the whole list, not one line per change
    }

    [Fact]
    public void Output_during_a_running_tool_call_replaces_its_line_and_the_result_follows_below()
    {
        var (r, c, _) = Renderer(animate: true);
        r.Render(new ToolCallStarted("c1", "run_tests", new Dictionary<string, object?> { ["project"] = "A.Tests" }));
        r.Render(new TextDelta("meanwhile\n"));
        r.Render(new ToolCallCompleted("c1", "run_tests", "ok", false));
        r.Render(new TurnCompleted(false, null, null));

        var o = c.Output;
        var running = o.LastIndexOf(" run_tests(project=A.Tests) ...", StringComparison.Ordinal);
        var text = o.IndexOf("meanwhile", StringComparison.Ordinal);
        var done = o.IndexOf("v run_tests(project=A.Tests)", StringComparison.Ordinal);
        Assert.True(running >= 0, o);
        Assert.True(running < text && text < done, o);
        Assert.EndsWith("\r\u001b[2K", o[..text]);   // the running line is erased, not left behind above the text
        Assert.DoesNotContain("- run_tests", o);
    }

    // ---- journal ----

    [Fact]
    public void Journal_records_mode_changes_turn_errors_and_recalled_lessons()
    {
        var journal = new SessionJournal();
        journal.RecordUser("do it");
        journal.Record(new LessonsRecalled(["Run tests per project"], ["l1", "l1", "l2"]));
        journal.Record(new TextDelta("thinking"));
        journal.Record(new ModeChanged("execute"));
        journal.Record(new TurnError(Error.Of("agent.turn_failed", "model\nexploded")));

        var lines = journal.Render().Split('\n');
        Assert.Equal(["l1", "l2"], journal.RecalledLessonIds);
        Assert.Contains("LESSONS recalled before planning: Run tests per project", lines);
        Assert.Contains("MODE -> execute", lines);
        Assert.Contains("TURN ERROR: model exploded", lines);
        // The assistant's text is written down before the event that followed it.
        Assert.True(Array.IndexOf(lines, "ASSISTANT: thinking") < Array.IndexOf(lines, "MODE -> execute"));
    }

    // ---- undo ----

    private sealed class NoCheckpointList : ICheckpointService
    {
        public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<Checkpoint>>.Fail("git.failed", "refs are locked"));
        public Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Undo_reports_why_the_checkpoints_cannot_be_listed()
    {
        var c = T.Console(interactive: true);
        var sut = new UndoAdapter(new FakeGit { IsRepo = true }, new NoCheckpointList(), c, new ConsoleGate());

        var result = await sut.UndoAsync(default);

        Assert.False(result.Success);
        Assert.Equal("Cannot list checkpoints: refs are locked", result.Message);
        Assert.Equal("", c.Output);   // nothing was asked
    }

    [Fact]
    public async Task Undo_without_a_terminal_to_confirm_on_restores_nothing()
    {
        var c = T.Console();
        var cps = new FakeCheckpoints();
        cps.Items.Add(new Checkpoint("id1", "before edit", DateTimeOffset.UnixEpoch));
        var sut = new UndoAdapter(new FakeGit { IsRepo = true }, cps, c, new ConsoleGate());

        var result = await sut.UndoAsync(default);

        Assert.False(result.Success);
        Assert.Equal("Non-interactive console: /undo needs confirmation.", result.Message);
        Assert.Null(cps.Restored);
    }

    [Fact]
    public async Task Undo_that_cannot_restore_reports_the_failure_and_is_not_journalled()
    {
        var c = T.Console(interactive: true);
        c.Input.PushTextWithEnter("y");
        var cps = new FakeCheckpoints { Report = Result<RestoreReport>.Fail("git.failed", "checkout refused") };
        cps.Items.Add(new Checkpoint("id1", "before edit", DateTimeOffset.UnixEpoch));
        var journal = new SessionJournal();
        var sut = new UndoAdapter(new FakeGit { IsRepo = true }, cps, c, new ConsoleGate(), journal);

        var result = await sut.UndoAsync(default);

        Assert.False(result.Success);
        Assert.Equal("Undo failed: checkout refused", result.Message);
        Assert.Contains("0 undo(s)", journal.Render());
    }

    // ---- log redaction ----

    private sealed class Capture : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void Redacting_sink_scrubs_secrets_inside_lists_and_destructured_objects()
    {
        var secrets = new SecretRegistry();
        secrets.Register("tenant-secret-42");
        var cap = new Capture();
        var log = new Serilog.LoggerConfiguration().WriteTo.Sink(new RedactingSink(cap, secrets)).CreateLogger();

        log.Information("Args {Args} request {@Request}", new[] { "--token", "tenant-secret-42" },
            new { Url = "https://x/?k=tenant-secret-42", Password = "hunter2", Nested = new { ApiKey = "abc" }, Attempts = 3 });

        var rendered = cap.Events[0].RenderMessage();
        Assert.DoesNotContain("tenant-secret-42", rendered);
        Assert.DoesNotContain("hunter2", rendered);
        Assert.DoesNotContain("abc", rendered);
        Assert.Contains("--token", rendered);          // what is not secret stays readable
        Assert.Contains("https://x/?k=", rendered);
        Assert.Contains("Attempts: 3", rendered);
    }

    // ---- line reader ----

    private sealed class Keys(params ConsoleKeyInfo[] keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public ConsoleKeyInfo ReadKey() => _q.Dequeue();
    }

    private static readonly ConsoleKeyInfo ShiftTab = new('\t', ConsoleKey.Tab, shift: true, alt: false, control: false);
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);

    [Fact]
    public async Task Line_reader_with_keys_forwards_shift_tab_to_the_mode_toggle()
    {
        var toggles = 0;
        var reader = new ConsoleLineReader(null, null, new Keys(ShiftTab, new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false), Enter), new StringWriter(), () => null);
        Action toggle = () => toggles++;
        reader.OnToggleMode = toggle;

        Assert.Same(toggle, reader.OnToggleMode);
        Assert.Equal("a", await reader.ReadAsync("> ", default));
        Assert.Equal(1, toggles);
    }

    [Fact]
    public void Line_reader_over_redirected_input_has_no_mode_toggle()
    {
        var reader = new ConsoleLineReader(null, null, null, new StringWriter(), () => null) { OnToggleMode = () => { } };
        Assert.Null(reader.OnToggleMode);
    }

    [Fact]
    public async Task Line_reader_over_redirected_input_writes_the_prompt_and_keeps_history_between_runs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ass-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "history.txt");
            var lines = new Queue<string?>(["first", "second", null]);
            var output = new StringWriter();
            var reader = new ConsoleLineReader(file, null, null, output, () => lines.Dequeue());

            Assert.Equal("first", await reader.ReadAsync("> ", default));
            var afterFirst = new InputHistory();
            afterFirst.Load(file);
            Assert.Equal(["first"], afterFirst.Items);            // saved at once: a crash loses nothing
            Assert.Equal("second", await reader.ReadAsync("> ", default));
            Assert.Null(await reader.ReadAsync("> ", default));   // end of input
            Assert.Equal("> > > ", output.ToString());
            reader.SaveHistory();

            var restored = new InputHistory();
            restored.Load(file);
            Assert.Equal(["first", "second"], restored.Items);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Line_reader_without_a_history_file_or_with_an_unusable_one_still_reads_and_saves_nothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ass-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var none = new ConsoleLineReader(null, null, null, new StringWriter(), () => "x");
            Assert.Equal("x", await none.ReadAsync("> ", default));
            none.SaveHistory();
            Assert.Empty(Directory.GetFileSystemEntries(dir));

            // The history path is a directory: loading and saving fail, reading input must not.
            var broken = new ConsoleLineReader(dir, null, null, new StringWriter(), () => "y");
            Assert.Equal("y", await broken.ReadAsync("> ", default));
            broken.SaveHistory();
            Assert.True(Directory.Exists(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- adapters over the real container ----

    [Fact]
    public async Task Git_operations_report_status_diffs_and_commit_through_the_mediator()
    {
        await using var app = new TestComposition();
        app.Write("a.txt", "one\n");
        var init = await app.Get<IGitService>().InitAsync(default);
        Assert.True(init.IsSuccess, init.Error?.ToString());
        var git = app.Get<IGitOperations>();
        Assert.IsType<MediatorGitOperations>(git);

        app.Write("a.txt", "one\ntwo\n");
        var status = await git.StatusAsync(default);
        Assert.True(status.IsSuccess, status.Error?.ToString());
        Assert.Contains(status.Value.Entries, e => e.Path == "a.txt");

        var unstaged = await git.DiffAsync(false, default);
        Assert.Contains("+two", unstaged.Value);
        Assert.DoesNotContain("+two", (await git.DiffAsync(true, default)).Value);
        Assert.Contains("+two", (await git.DiffAllAsync(default)).Value);

        var commit = await git.CommitAsync("feat: add two", default);
        Assert.True(commit.IsSuccess, commit.Error?.ToString());
        Assert.DoesNotContain((await git.StatusAsync(default)).Value.Entries, e => e.Path == "a.txt");
        Assert.Equal("", (await git.DiffAllAsync(default)).Value.Trim());
    }

    private sealed class TwoDiffs(Result<string> unstaged, Result<string> staged) : IGitOperations
    {
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> DiffAsync(bool isStaged, CancellationToken ct) => Task.FromResult(isStaged ? staged : unstaged);
        public Task<Result<string>> CommitAsync(string message, CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("U", "S", "U\nS")]
    [InlineData("U", "", "U")]
    [InlineData("", "S", "S")]
    [InlineData("", "", "")]
    public async Task Default_all_changes_diff_joins_the_unstaged_and_the_staged_diff(string unstaged, string staged, string expected)
    {
        IGitOperations git = new TwoDiffs(Result<string>.Ok(unstaged), Result<string>.Ok(staged));
        Assert.Equal(expected, (await git.DiffAllAsync(default)).Value);
    }

    [Fact]
    public async Task Default_all_changes_diff_fails_when_either_diff_fails()
    {
        IGitOperations first = new TwoDiffs(Result<string>.Fail("git.failed", "unstaged broke"), Result<string>.Ok("S"));
        IGitOperations second = new TwoDiffs(Result<string>.Ok("U"), Result<string>.Fail("git.failed", "staged broke"));

        Assert.Equal("unstaged broke", (await first.DiffAllAsync(default)).Error!.Message);
        Assert.Equal("staged broke", (await second.DiffAllAsync(default)).Error!.Message);
    }

    [Fact]
    public async Task Lesson_health_finds_lessons_whose_paths_are_gone_or_that_were_never_recalled()
    {
        await using var app = new TestComposition();
        app.Write(Path.Combine("src", "Kept.cs"), "class Kept {}");
        var store = app.Get<ILessonStore>();
        var dead = await store.SaveAsync(new LessonDraft("Regenerate the client after schema edits", LessonKind.Practice, "editing the schema", "Run the generator", null, ["codegen"], ["gone/Client.cs"]), default);
        var alive = await store.SaveAsync(new LessonDraft("Keep Kept sealed", LessonKind.Practice, "touching Kept", "Do not unseal it", null, ["design"], ["src/Kept.cs"]), default);
        Assert.True(dead.IsSuccess && alive.IsSuccess, $"{dead.Error} {alive.Error}");
        var mediator = app.Get<Mediator.IMediator>();

        var now = await new MediatorLessonHealth(mediator).FindStaleAsync(default);
        var stale = Assert.Single(now);
        Assert.Equal(dead.Value.Lesson.Id, stale.Lesson.Id);
        Assert.Equal(["none of its paths exist any more: gone/Client.cs"], stale.Reasons);

        var later = await new MediatorLessonHealth(mediator, new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(200))).FindStaleAsync(default);
        Assert.Equal(2, later.Count);
        Assert.All(later, s => Assert.Contains(s.Reasons, r => r.StartsWith("never recalled in ", StringComparison.Ordinal)));
    }
}
