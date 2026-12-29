using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Ass.Agent.Tools;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Domain.Common;
using Serilog.Core;
using Serilog.Events;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Tests.App;

public class AdapterTests
{
    private sealed class FakePresenter(ApprovalChoice choice, string? comment = null) : IApprovalPresenter
    {
        public ApprovalRequest? Seen { get; private set; }
        public Task<Ass.Cli.Ui.ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Seen = request;
            return Task.FromResult(new Ass.Cli.Ui.ApprovalDecision(choice, "why", comment));
        }
    }

    [Theory]
    [InlineData(ApprovalChoice.Accept, "edit_file", AgentDecision.Approve)]
    [InlineData(ApprovalChoice.Reject, "edit_file", AgentDecision.Reject)]
    [InlineData(ApprovalChoice.AlwaysAllow, "edit_file", AgentDecision.AlwaysApproveTool)]
    [InlineData(ApprovalChoice.AlwaysAllow, "apply_refactoring", AgentDecision.AlwaysApproveTool)]
    [InlineData(ApprovalChoice.AlwaysAllow, "run_shell", AgentDecision.AlwaysApproveToolWithArguments)]
    [InlineData(ApprovalChoice.AlwaysAllow, "git_commit", AgentDecision.AlwaysApproveToolWithArguments)]
    public async Task Approval_decision_mapping(ApprovalChoice choice, string tool, AgentDecision expected)
    {
        var presenter = new FakePresenter(choice);
        var sut = new ApprovalHandlerAdapter(presenter, new ConsoleGate());
        var req = new ToolApprovalRequest("r1", tool, new Dictionary<string, object?> { ["path"] = "a.cs" }, "--- a\n+++ b\n@@\n-x\n+y");
        Assert.Equal(expected, await sut.DecideAsync(req, default));
        Assert.Equal(tool, presenter.Seen!.ToolName);
        Assert.Equal(req.DiffText, presenter.Seen.Diff);
        Assert.Contains("path=a.cs", presenter.Seen.ArgumentsSummary);
    }

    [Theory]
    [InlineData("run_shell", PreviewKind.Command)]
    [InlineData("shell_start", PreviewKind.Command)]
    [InlineData("edit_file", PreviewKind.Diff)]
    [InlineData("git_commit", PreviewKind.Diff)]
    [InlineData("apply_delegated_edits", PreviewKind.Diff)]
    [InlineData("delegate_edits", PreviewKind.Text)]
    [InlineData("delete_paths", PreviewKind.Text)]
    [InlineData("mode_set", PreviewKind.Text)]
    public async Task Preview_kind_follows_the_tool_and_only_a_typed_comment_is_passed_on(string tool, PreviewKind kind)
    {
        var presenter = new FakePresenter(ApprovalChoice.Reject, "do it differently");
        var request = new ToolApprovalRequest("r1", tool, null, "text");
        Assert.Equal(new ApprovalAnswer(AgentDecision.Reject, "do it differently"), await new ApprovalHandlerAdapter(presenter, new ConsoleGate()).AnswerAsync(request, default));
        Assert.Equal(kind, presenter.Seen!.Kind);
        Assert.Null((await new ApprovalHandlerAdapter(new FakePresenter(ApprovalChoice.Reject), new ConsoleGate()).AnswerAsync(request, default)).Comment);
    }

    [Fact]
    public async Task Skill_trust_prompt_lists_names_and_follows_answer()
    {
        var c = T.Console(interactive: true);
        var sut = new SkillTrustPromptAdapter(c, T.Theme(c), new ConsoleGate());
        c.Input.PushTextWithEnter("y");
        Assert.True(await sut.ConfirmAsync(new SkillTrustRequest("/p/.ass/skills", "k", ["alpha", "beta"]), default));
        Assert.Contains("alpha", c.Output);
        Assert.Contains("beta", c.Output);

        var c2 = T.Console(interactive: true);
        var sut2 = new SkillTrustPromptAdapter(c2, T.Theme(c2), new ConsoleGate());
        c2.Input.PushTextWithEnter("n");
        Assert.False(await sut2.ConfirmAsync(new SkillTrustRequest("/p", "k", ["alpha"]), default));
    }

    [Fact]
    public async Task Skill_trust_declines_when_not_interactive()
    {
        var c = T.Console();
        Assert.False(await new SkillTrustPromptAdapter(c, T.Theme(c), new ConsoleGate()).ConfirmAsync(new SkillTrustRequest("/p", "k", ["a"]), default));
    }

    [Theory]
    [InlineData("ls -la", false)]
    [InlineData("git status", false)]
    [InlineData("git diff --stat", false)]
    [InlineData("dotnet build", false)]
    [InlineData("dotnet test --no-build", false)]
    [InlineData("dotnet format", true)]
    [InlineData("dotnet restore", true)]
    [InlineData("git checkout main", true)]
    [InlineData("git config user.name x", true)]
    [InlineData("sed -i s/a/b/ f.cs", true)]
    [InlineData("cat a.cs > b.cs", true)]
    [InlineData("ls && rm -rf x", true)]
    [InlineData("echo $(rm x)", true)]
    [InlineData("rm file.cs", true)]
    [InlineData("", false)]
    // stream plumbing and pipes into read-only filters write nothing
    [InlineData("dotnet test 2>&1 | tail -20", false)]
    [InlineData("dotnet build 2>&1", false)]
    [InlineData("git log --oneline | head -5", false)]
    [InlineData("cat a.cs | grep -n foo | wc -l", false)]
    [InlineData("ls -la 2>/dev/null | sort | uniq -c", false)]
    [InlineData("rm a.cs 2>&1 | tail", true)]
    [InlineData("git status | tee out.txt", true)]
    [InlineData("git status | xargs rm", true)]
    [InlineData("git status | sort -o out.txt", true)]
    [InlineData("git status | uniq a b", true)]
    [InlineData("git status | sh", true)]
    [InlineData("git status || rm x", true)]
    [InlineData("git status |", true)]
    [InlineData("ls 2>err.txt", true)]
    [InlineData("ls > /dev/null; rm x", true)]
    [InlineData("ls & rm x", true)]
    [InlineData("env FOO=1 rm x", true)]
    public void Shell_classifier(string command, bool mutates) => Assert.Equal(mutates, ShellMutationClassifier.MayMutateSources(command));

    [Theory]
    [InlineData("git status", ShellEffect.None)]
    [InlineData("dotnet --info", ShellEffect.None)]
    [InlineData("dotnet build", ShellEffect.BuildOutputs)] // implicit restore: references may resolve differently afterwards
    [InlineData("dotnet test --no-build 2>&1 | tail -5", ShellEffect.BuildOutputs)]
    [InlineData("dotnet restore", ShellEffect.Sources)]
    [InlineData("dotnet build && rm x", ShellEffect.Sources)]
    public void Shell_classifier_effect(string command, ShellEffect effect) => Assert.Equal(effect, ShellMutationClassifier.Classify(command));

    private sealed class DirRoot(string root) : Ass.Application.Abstractions.IWorkspaceRoot
    {
        public string RootPath => root;
        public Ass.Domain.Common.Result<string> Resolve(string path) => Path.Combine(root, path);
        public string ToRelative(string absolutePath) => Path.GetRelativePath(root, absolutePath);
    }

    [Fact]
    public void Edited_files_are_pushed_into_the_loaded_workspace_without_a_reload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ass-inv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "A.cs"), "class A { int fixedNow; }");
            var ws = new FakeWorkspace();
            var sut = new WorkspaceInvalidator(ws, new DirRoot(dir));

            sut.OnToolStarted("1", new Dictionary<string, object?> { ["path"] = "A.cs" });
            Assert.False(sut.OnToolCompleted("1", ToolNames.EditFile));
            sut.OnToolStarted("2", new Dictionary<string, object?> { ["path"] = "Missing.cs" }); // failed tool: nothing on disk
            sut.OnToolCompleted("2", ToolNames.WriteFile);

            var written = Assert.Single(ws.Written);
            Assert.Equal(Path.Combine(dir, "A.cs"), written.Path);
            Assert.Contains("fixedNow", written.Text);
            Assert.Equal(0, ws.Invalidations);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Every_file_of_a_batch_edit_is_pushed_into_the_loaded_workspace()
    {
        using var dir = new DisposableDir();
        File.WriteAllText(Path.Combine(dir.Path, "A.cs"), "class A;");
        File.WriteAllText(Path.Combine(dir.Path, "B.cs"), "class B;");
        var ws = new FakeWorkspace();
        using var sut = new WorkspaceInvalidator(ws, new DirRoot(dir.Path)) { PrefetchDelay = TimeSpan.Zero };
        using var json = System.Text.Json.JsonDocument.Parse("""[{"path":"A.cs","old_text":"a","new_text":"b"},{"path":"B.cs","old_text":"a","new_text":"b"},{"path":"A.cs","old_text":"c","new_text":"d"}]""");

        sut.OnToolStarted("1", new Dictionary<string, object?> { ["edits"] = json.RootElement });
        Assert.False(sut.OnToolCompleted("1", ToolNames.EditFiles));
        Assert.Equal(["class A;", "class B;"], ws.Written.Select(w => w.Text));
        Assert.Equal(0, ws.Invalidations);

        sut.OnToolStarted("2", null);   // unknown files: reload instead of keeping stale text
        sut.OnToolCompleted("2", ToolNames.EditFiles);
        Assert.Equal(1, ws.Invalidations);
    }

    private sealed class DisposableDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ass-inv-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    [Fact]
    public void Invalidator_only_after_mutating_calls()
    {
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws);
        sut.OnToolStarted("1", new Dictionary<string, object?> { ["command"] = "git status" });
        Assert.False(sut.OnToolCompleted("1", ToolNames.RunShell));
        sut.OnToolStarted("2", new Dictionary<string, object?> { ["command"] = "rm a.cs" });
        Assert.True(sut.OnToolCompleted("2", ToolNames.RunShell));
        sut.OnToolStarted("3", null);
        Assert.True(sut.OnToolCompleted("3", ToolNames.GitCreateBranch));
        sut.OnToolStarted("4", null);
        Assert.False(sut.OnToolCompleted("4", ToolNames.ReadFile));
        Assert.Equal(2, ws.Invalidations);
    }

    [Fact]
    public void Build_and_test_revalidate_the_workspace_without_announcing_a_reload()
    {
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws) { PrefetchDelay = TimeSpan.Zero };
        sut.OnToolStarted("1", new Dictionary<string, object?> { ["command"] = "dotnet build 2>&1 | tail -20" });
        Assert.False(sut.OnToolCompleted("1", ToolNames.RunShell)); // sources untouched: nothing to tell the user
        Assert.Equal(1, ws.Invalidations);                          // but the restore may have changed references
        Assert.Equal(1, ws.Prefetches);
    }

    [Theory]
    [InlineData(ToolNames.BuildProject)]
    [InlineData(ToolNames.RunTests)]
    [InlineData(ToolNames.RunAffectedTests)]
    [InlineData(ToolNames.ListTests)]
    public void Dedicated_build_and_test_tools_revalidate_like_dotnet_build(string tool)
    {
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws) { PrefetchDelay = TimeSpan.Zero };
        sut.OnToolStarted("1", new Dictionary<string, object?> { ["project"] = "src/App" });
        Assert.False(sut.OnToolCompleted("1", tool)); // sources untouched: nothing to tell the user
        Assert.Equal(1, ws.Invalidations);            // but the implicit restore may have changed references
        Assert.Equal(1, ws.Prefetches);
    }

    [Fact]
    public void An_edit_that_cannot_be_handed_over_is_checked_in_the_background()
    {
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws) { PrefetchDelay = TimeSpan.Zero }; // no root: the path cannot be resolved
        sut.OnToolStarted("1", new Dictionary<string, object?> { ["path"] = "A.cs" });
        Assert.False(sut.OnToolCompleted("1", ToolNames.WriteFile));
        Assert.Equal(1, ws.Invalidations);
        Assert.Equal(1, ws.Prefetches);
        Assert.Empty(ws.Written);
    }

    [Fact]
    public void Invalidation_starts_a_background_refresh_at_once_when_there_is_no_delay()
    {
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws) { PrefetchDelay = TimeSpan.Zero };
        sut.OnToolStarted("1", new Dictionary<string, object?> { ["command"] = "git status" });
        sut.OnToolCompleted("1", ToolNames.RunShell);
        Assert.Equal(0, ws.Prefetches);
        sut.OnToolStarted("2", new Dictionary<string, object?> { ["command"] = "rm a.cs" });
        sut.OnToolCompleted("2", ToolNames.RunShell);
        Assert.Equal(1, ws.Prefetches);
    }

    [Fact]
    public async Task A_burst_of_invalidations_is_debounced_into_one_background_refresh()
    {
        var ws = new FakeWorkspace();
        using var sut = new WorkspaceInvalidator(ws) { PrefetchDelay = TimeSpan.FromMilliseconds(150) };
        for (var i = 0; i < 3; i++)
        {
            sut.OnToolStarted("c" + i, new Dictionary<string, object?> { ["command"] = "rm a.cs" });
            sut.OnToolCompleted("c" + i, ToolNames.RunShell);
        }
        Assert.Equal(3, ws.Invalidations);
        Assert.Equal(0, ws.Prefetches); // not yet: still inside the delay
        for (var i = 0; i < 100 && ws.Prefetches == 0; i++) await Task.Delay(50);
        await Task.Delay(300);
        Assert.Equal(1, ws.Prefetches);
    }

    [Fact]
    public void Arguments_of_calls_that_never_complete_are_dropped()
    {
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws);
        sut.OnToolStarted("cancelled", new Dictionary<string, object?> { ["path"] = "a.cs", ["content"] = new string('x', 10_000) });
        Assert.Equal(1, sut.PendingCalls);
        sut.Reset();
        Assert.Equal(0, sut.PendingCalls);
        Assert.False(sut.OnToolCompleted("cancelled", ToolNames.RunShell)); // a late completion finds nothing and does nothing
        Assert.Equal(0, ws.Invalidations);

        for (var i = 0; i < 1000; i++) sut.OnToolStarted("lost" + i, null); // and the table cannot grow without bound
        Assert.True(sut.PendingCalls <= 256);
    }

    [Fact]
    public async Task Turn_hooks_forget_calls_of_the_previous_turn()
    {
        var ws = new FakeWorkspace();
        var invalidator = new WorkspaceInvalidator(ws);
        invalidator.OnToolStarted("cancelled", new Dictionary<string, object?> { ["command"] = "rm a.cs" });
        await new WorkspaceTurnHooks(ws, null, invalidator).BeginTurnAsync(default);
        Assert.Equal(0, invalidator.PendingCalls);
    }

    private sealed class CountingReset : Ass.Infrastructure.Refactoring.IRefactoringTurnReset
    {
        public int Resets { get; private set; }
        public void Reset() => Resets++;
    }

    [Fact]
    public async Task Turn_hooks_clear_pending_refactoring_previews()
    {
        var reset = new CountingReset();
        await new WorkspaceTurnHooks(new FakeWorkspace(), reset).BeginTurnAsync(default);
        Assert.Equal(1, reset.Resets);
    }

    [Fact]
    public async Task Turn_hooks_begin_turn_and_prefetch()
    {
        var ws = new FakeWorkspace();
        await new WorkspaceTurnHooks(ws).BeginTurnAsync(default);
        Assert.Equal(1, ws.BeginTurns);
        Assert.Equal(1, ws.Prefetches);
    }

    // ---- event rendering ----

    private sealed class Sink : ISessionStateSink
    {
        public IReadOnlyList<TodoItem> Todos { get; private set; } = [];
        public AgentMode? Mode { get; private set; }
        public void TodosChanged(IReadOnlyList<TodoItem> todos) => Todos = todos;
        public void ModeChanged(AgentMode mode) => Mode = mode;
    }

    [Fact]
    public void Event_stream_renders_text_tools_todos_mode_and_tokens()
    {
        var c = T.Console();
        var ws = new FakeWorkspace();
        var sink = new Sink();
        var sut = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), sink, new WorkspaceInvalidator(ws));
        sut.BeginTurn();
        sut.Render(new TextDelta("Hello "));
        sut.Render(new TextDelta("world"));
        sut.Render(new ToolCallStarted("c1", "run_shell", new Dictionary<string, object?> { ["command"] = "rm x.cs" }));
        sut.Render(new ToolCallCompleted("c1", "run_shell", "ok", false));
        sut.Render(new ToolCallStarted("c2", "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }));
        sut.Render(new ToolCallCompleted("c2", "read_file", "ERROR [x]: nope", false));
        sut.Render(new TodoUpdated([new TodoItemInfo(1, "write tests", false), new TodoItemInfo(2, "ship", true)]));
        sut.Render(new ModeChanged("execute"));
        sut.Render(new TurnCompleted(false, 120, 45));

        var o = c.Output;
        Assert.Contains("Hello world", o);
        Assert.Contains("Shell rm x.cs", o);
        Assert.Contains("v Shell rm x.cs", o);
        Assert.DoesNotContain("completed", o);
        Assert.Contains("Read a.cs failed", o);
        Assert.Contains("failed", o);
        Assert.Contains("write tests", o);
        Assert.Contains("[EXECUTE]", o);
        Assert.Contains("120 in · 45 out tokens", o);
        Assert.Equal(2, sink.Todos.Count);
        Assert.Equal(TodoStatus.Done, sink.Todos[1].Status);
        Assert.Equal(AgentMode.Execute, sink.Mode);
        Assert.Equal(1, ws.Invalidations);
    }

    [Fact]
    public void A_rejected_call_is_reported_once_and_never_as_done()
    {
        var c = T.Console();
        var sut = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), new Sink(), new WorkspaceInvalidator(new FakeWorkspace()));
        sut.Render(new ApprovalResolved("r", "run_shell", Ass.Agent.Runtime.ApprovalDecision.Reject));
        sut.Render(new ToolCallCompleted("c", "run_shell", "Tool call invocation rejected. Rejected by the user.", false));
        Assert.Contains("rejected", c.Output);
        Assert.DoesNotContain(T.Theme(c).Check, c.Output);
    }

    [Fact]
    public void History_pruning_is_shown_as_one_dim_line()
    {
        var c = T.Console();
        var sut = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), new Sink(), new WorkspaceInvalidator(new FakeWorkspace()));
        sut.BeginTurn();
        sut.Render(new HistoryPruned(3, 48_200));
        sut.Render(new HistoryPruned(1, 0));
        Assert.Contains("trimmed 3 old tool result(s) from the history: about 48.2k characters freed", c.Output);
        Assert.Contains("trimmed 1 old tool result(s) from the history", c.Output);
        Assert.DoesNotContain("about 0", c.Output);
        Assert.Equal(2, c.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Error_and_cancellation_are_rendered()
    {
        var c = T.Console();
        var sut = new AgentEventRenderer(c, T.Theme(c), new ConsoleGate(), new Sink(), new WorkspaceInvalidator(new FakeWorkspace()));
        sut.BeginTurn();
        sut.Render(new TurnError(Error.Of("agent.turn_failed", "model exploded")));
        Assert.Equal("model exploded", sut.LastError);
        sut.Render(new TurnCompleted(true, null, null));
        Assert.Contains("model exploded", c.Output);
        Assert.Contains("Turn cancelled", c.Output);
    }

    // ---- undo ----

    private static UndoAdapter Undo(FakeGit git, FakeCheckpoints cps, Spectre.Console.Testing.TestConsole c) => new(git, cps, c, new ConsoleGate());

    [Fact]
    public async Task Undo_without_repo_explains()
    {
        var r = await Undo(new FakeGit { IsRepo = false }, new FakeCheckpoints(), T.Console(true)).UndoAsync(default);
        Assert.False(r.Success);
        Assert.Contains("not a git repository", r.Message);
    }

    [Fact]
    public async Task Undo_without_checkpoints()
    {
        var r = await Undo(new FakeGit { IsRepo = true }, new FakeCheckpoints(), T.Console(true)).UndoAsync(default);
        Assert.False(r.Success);
        Assert.Contains("no checkpoints", r.Message);
    }

    [Fact]
    public async Task Undo_restores_latest_after_confirmation_and_reports_partial_failure()
    {
        var cps = new FakeCheckpoints();
        cps.Items.Add(new Checkpoint("old", "old", DateTimeOffset.UnixEpoch));
        cps.Items.Add(new Checkpoint("new", "turn-2", DateTimeOffset.UnixEpoch.AddHours(1)));
        var c = T.Console(true);
        c.Input.PushTextWithEnter("y");
        var r = await Undo(new FakeGit { IsRepo = true }, cps, c).UndoAsync(default);
        Assert.True(r.Success);
        Assert.Equal("new", cps.Restored);
        Assert.Contains("2 file(s) written", r.Message);

        cps.Report = Result<RestoreReport>.Ok(new RestoreReport(1, 0, ["a.cs: locked"]));
        var c2 = T.Console(true);
        c2.Input.PushTextWithEnter("y");
        var partial = await Undo(new FakeGit { IsRepo = true }, cps, c2).UndoAsync(default);
        Assert.False(partial.Success);
        Assert.Contains("a.cs: locked", partial.Message);
    }

    [Fact]
    public async Task Undo_declined_does_not_restore()
    {
        var cps = new FakeCheckpoints();
        cps.Items.Add(new Checkpoint("c", "l", DateTimeOffset.UtcNow));
        var c = T.Console(true);
        c.Input.PushTextWithEnter("n");
        var r = await Undo(new FakeGit { IsRepo = true }, cps, c).UndoAsync(default);
        Assert.False(r.Success);
        Assert.Null(cps.Restored);
    }

    // ---- redaction ----

    private sealed class Capture : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void Redacting_sink_scrubs_registered_secrets_and_apikey_properties()
    {
        var secrets = new SecretRegistry();
        secrets.Register("super-secret-value");
        var cap = new Capture();
        var log = new Serilog.LoggerConfiguration().WriteTo.Sink(new RedactingSink(cap, secrets)).CreateLogger();
        log.Information("Calling with {Header} and {ApiKey}", "Bearer super-secret-value", "xyz123456");
        log.Information("key sk-abcdefghijklmnopqrstuvwxyz leaked");
        log.Error(new InvalidOperationException("failed with super-secret-value"), "boom");

        var rendered = cap.Events.Select(e => e.RenderMessage()).ToList();
        Assert.DoesNotContain(rendered, r => r.Contains("super-secret-value") || r.Contains("xyz123456") || r.Contains("sk-abcdef"));
        Assert.Contains("***", rendered[0]);
        Assert.Null(cap.Events[2].Exception);
    }

    [Fact]
    public void Redacting_sink_scrubs_header_values_inside_dictionaries_and_messages()
    {
        var secrets = new SecretRegistry();
        secrets.Register("tenant-secret-42");
        var cap = new Capture();
        var log = new Serilog.LoggerConfiguration().WriteTo.Sink(new RedactingSink(cap, secrets)).CreateLogger();
        log.Information("Headers {Headers} and text tenant-secret-42", new Dictionary<string, string> { ["X-Tenant"] = "tenant-secret-42" });
        var rendered = cap.Events[0].RenderMessage();
        Assert.DoesNotContain("tenant-secret-42", rendered);
    }
}
