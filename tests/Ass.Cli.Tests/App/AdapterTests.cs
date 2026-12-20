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
    private sealed class FakePresenter(ApprovalChoice choice) : IApprovalPresenter
    {
        public ApprovalRequest? Seen { get; private set; }
        public Task<Ass.Cli.Ui.ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Seen = request;
            return Task.FromResult(new Ass.Cli.Ui.ApprovalDecision(choice));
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
    public void Shell_classifier(string command, bool mutates) => Assert.Equal(mutates, ShellMutationClassifier.MayMutateSources(command));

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
        Assert.Contains("run_shell(command=rm x.cs)", o);
        Assert.Contains("v run_shell(command=rm x.cs)", o);
        Assert.DoesNotContain("completed", o);
        Assert.Contains("read_file", o);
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
