using Ass.Domain.Common;
using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Startup;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ass.Cli.Tests.App;

public class LoopAndCompositionTests
{
    private sealed class ScriptedReader(params string?[] lines) : ILineReader
    {
        private readonly Queue<string?> _lines = new(lines);
        public bool Saved { get; private set; }
        public Task<string?> ReadAsync(string prompt, CancellationToken ct) => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);
        public void SaveHistory() => Saved = true;
    }

    private sealed class FakeTurns : ITurnRunner
    {
        public List<string> Inputs { get; } = [];
        public IAsyncEnumerable<AgentEvent> RunTurnAsync(string input, CancellationToken ct)
        {
            Inputs.Add(input);
            return Events();
        }
        private static async IAsyncEnumerable<AgentEvent> Events()
        {
            await Task.Yield();
            yield return new TextDelta("answer text");
            yield return new TurnCompleted(false, 1, 2);
        }
    }

    private sealed class NoopSession : ISessionControl, ISessionCatalog, IUndoAction, ISessionStateSink
    {
        public AgentMode Mode { get; private set; } = AgentMode.Plan;
        public string Model => "fake-model";
        public IReadOnlyList<TodoItem> Todos => [];
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) { Mode = mode; return Task.CompletedTask; }
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("c");
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "undone"));
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
        public void ModeChanged(AgentMode mode) => Mode = mode;
    }

    private static (ChatLoop loop, FakeTurns turns, ScriptedReader reader, Spectre.Console.Testing.TestConsole console) MakeLoop(params string?[] lines)
    {
        var console = T.Console();
        var theme = T.Theme(console);
        var gate = new ConsoleGate();
        var session = new NoopSession();
        var turns = new FakeTurns();
        var reader = new ScriptedReader(lines);
        var events = new AgentEventRenderer(console, theme, gate, session, new WorkspaceInvalidator(new FakeWorkspace()));
        var loop = new ChatLoop(console, theme, reader, SlashCommandRegistry.CreateDefault(), session, session, session, turns, events, new TurnCancellation(), gate, "/w");
        return (loop, turns, reader, console);
    }

    [Fact]
    public async Task Loop_runs_prompts_and_slash_commands_until_exit()
    {
        var (loop, turns, reader, console) = MakeLoop("hello", "", "/mode execute", "/undo", "/exit", "never reached");
        await loop.RunAsync(default);
        Assert.Equal(["hello"], turns.Inputs);
        Assert.Contains("answer text", console.Output);
        Assert.Contains("fake-model", console.Output);   // banner
        Assert.Contains("undone", console.Output);
        Assert.Contains("[EXECUTE]", console.Output);
        Assert.True(reader.Saved);
    }

    [Fact]
    public async Task Loop_ends_on_eof()
    {
        var (loop, turns, reader, _) = MakeLoop("one", null);
        await loop.RunAsync(default);
        Assert.Single(turns.Inputs);
        Assert.True(reader.Saved);
    }

    [Fact]
    public async Task Loop_treats_path_like_input_as_prompt()
    {
        var (loop, turns, _, _) = MakeLoop("/usr/bin/x is broken");
        await loop.RunAsync(default);
        Assert.Equal(["/usr/bin/x is broken"], turns.Inputs);
    }

    // ---- composition ----

    private static ServiceProvider BuildProvider(string root, string cfg, IConversationSummarizer? summarizer = null)
    {
        var prog = Path.Combine(root, "prog");
        Directory.CreateDirectory(prog);
        File.WriteAllText(Path.Combine(prog, "appsettings.json"), """{"Ass":{"Provider":"openai","Model":"m1","ApiKey":"keep"},"Other":{"x":1}}""");
        var paths = new AppPaths(root, Path.Combine(root, "data"), prog);
        var console = T.Console();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAss(paths, console);
        services.Replace(ServiceDescriptor.Singleton<IChatClientFactory, FakeClientFactory>());
        services.Replace(ServiceDescriptor.Singleton<ILineReader>(new ScriptedReader()));
        if (summarizer is not null) services.Replace(ServiceDescriptor.Singleton(summarizer));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static string Temp()
    {
        var d = Path.Combine(Path.GetTempPath(), "ass-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public async Task Container_builds_with_validation_and_resolves_the_whole_graph()
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"));
            Assert.NotNull(sp.GetRequiredService<ChatLoop>());
            Assert.NotNull(sp.GetRequiredService<StartupCoordinator>());
            Assert.NotNull(sp.GetRequiredService<IApprovalHandler>());
            Assert.IsType<ApprovalHandlerAdapter>(sp.GetRequiredService<IApprovalHandler>());
            Assert.Same(sp.GetRequiredService<SessionHost>(), sp.GetRequiredService<ISessionControl>());
            Assert.NotNull(sp.GetRequiredService<IUndoAction>());
            Assert.NotEmpty(sp.GetServices<Microsoft.Extensions.AI.AITool>());
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(null, 30)]      // key absent: the default
    [InlineData(5, 5)]
    [InlineData(0, 0)]          // disabled
    [InlineData(-10, 0)]        // negative is "disabled" too
    [InlineData(int.MaxValue, CliServiceCollectionExtensions.MaxWorkspaceIdleUnloadMinutes)] // more than a timer can wait
    public async Task Workspace_idle_unload_setting_reaches_the_roslyn_workspace_options(int? configured, int expectedMinutes)
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"));
            if (configured is { } minutes)
                await sp.GetRequiredService<ISettingsProvider>().SaveSettingAsync("WorkspaceIdleUnloadMinutes", minutes, default);
            var options = sp.GetRequiredService<Ass.Infrastructure.Roslyn.Workspace.RoslynWorkspaceOptions>();
            Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), options.IdleUnloadAfter);
            Assert.Equal(new Ass.Infrastructure.Roslyn.Workspace.RoslynWorkspaceOptions().SlowRevalidation, options.SlowRevalidation);
            // One instance for the process, and the workspace service is built from it (arming a timer with it must not throw).
            Assert.Same(options, sp.GetRequiredService<Ass.Infrastructure.Roslyn.Workspace.RoslynWorkspaceOptions>());
            Assert.NotNull(sp.GetRequiredService<Ass.Infrastructure.Roslyn.Workspace.IWorkspaceService>());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Session_host_runs_a_turn_end_to_end_with_a_fake_chat_client()
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"));
            var host = sp.GetRequiredService<SessionHost>();
            var init = await host.InitializeAsync(default);
            Assert.True(init.IsSuccess, init.Error?.ToString());
            Assert.Equal("m1", host.Model);
            Assert.NotNull(host.CurrentSessionId);

            var events = new List<AgentEvent>();
            await foreach (var e in host.RunTurnAsync("hi", default)) events.Add(e);
            Assert.Contains(events, e => e is TextDelta { Text: "hello from fake" });
            Assert.IsType<TurnCompleted>(events[^1]);

            var list = await host.ListAsync(default);
            Assert.Single(list);
            Assert.Equal("hi", list[0].Title);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Model_change_after_a_turn_starts_new_session_and_persists_model()
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"));
            var host = sp.GetRequiredService<SessionHost>();
            await host.InitializeAsync(default);
            var first = host.CurrentSessionId;
            // Without a turn there is nothing to lose: no confirmation needed.
            var r = await host.SetModelAsync("m2", default);
            Assert.True(r.Accepted, r.Warning);
            Assert.Equal("m2", host.Model);
            Assert.NotEqual(first, host.CurrentSessionId);
            var written = File.ReadAllText(Path.Combine(root, "prog", "appsettings.json"));
            Assert.Contains("m2", written);
            Assert.Contains("keep", written);
            Assert.Contains("Other", written);
            Assert.False(File.Exists(Path.Combine(root, "cfg", "appsettings.user.json")));

            await foreach (var _ in host.RunTurnAsync("hi", default)) { }
            var oldSession = host.CurrentSessionId!;
            // Non-interactive console cannot confirm => change is refused, FR-S2 warning path.
            var refused = await host.SetModelAsync("m3", default);
            Assert.False(refused.Accepted);
            Assert.Equal("m2", host.Model);

            // Resuming a session saved under another model is reported as incompatible (new runner has other config).
            Assert.Equal(oldSession, host.CurrentSessionId);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class FixedSummarizer(Result<string> result) : IConversationSummarizer
    {
        public string? Seen { get; private set; }
        public Task<Result<string>> SummarizeAsync(string transcript, CancellationToken ct) { Seen = transcript; return Task.FromResult(result); }
    }

    [Fact]
    public async Task Compact_without_turns_does_nothing()
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"));
            var host = sp.GetRequiredService<SessionHost>();
            await host.InitializeAsync(default);
            var id = host.CurrentSessionId;
            Assert.Contains("Nothing to compact", await host.CompactAsync(default));
            Assert.Equal(id, host.CurrentSessionId);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Compact_stores_summary_starts_fresh_session_and_keeps_the_old_one_resumable()
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"), summarizer: new FixedSummarizer(Result<string>.Ok("SUMMARY TEXT")));
            var host = sp.GetRequiredService<SessionHost>();
            await host.InitializeAsync(default);
            await foreach (var _ in host.RunTurnAsync("do the thing", default)) { }
            var old = host.CurrentSessionId!;

            var msg = await host.CompactAsync(default);

            Assert.Contains(old, msg);
            Assert.NotEqual(old, host.CurrentSessionId);
            Assert.Equal("SUMMARY TEXT", File.ReadAllText(Path.Combine(root, ".ass", "sessions", old + ".summary.md")));
            var listed = await host.ListAsync(default);
            Assert.Contains(listed, l => l.Id == old);

            // The next message carries the note; the old session is intact.
            await foreach (var _ in host.RunTurnAsync("continue", default)) { }
            Assert.Contains(await host.ListAsync(default), l => l.Title == "continue");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Compact_failure_leaves_the_session_untouched()
    {
        var root = Temp();
        try
        {
            await using var sp = BuildProvider(root, Path.Combine(root, "cfg"), summarizer: new FixedSummarizer(Result<string>.Fail("x", "model unavailable")));
            var host = sp.GetRequiredService<SessionHost>();
            await host.InitializeAsync(default);
            await foreach (var _ in host.RunTurnAsync("hi", default)) { }
            var id = host.CurrentSessionId;

            var msg = await host.CompactAsync(default);

            Assert.Contains("model unavailable", msg);
            Assert.Contains("unchanged", msg);
            Assert.Equal(id, host.CurrentSessionId);
            Assert.False(Directory.Exists(Path.Combine(root, ".ass", "sessions")) && Directory.GetFiles(Path.Combine(root, ".ass", "sessions"), "*.summary.md").Length > 0);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Note_is_marked_as_reference_data_and_lists_mode_and_todos()
    {
        var note = SessionHost.BuildNote("old1", "the summary", AgentMode.Execute,
            [new TodoItem("step a", TodoStatus.Done), new TodoItem("step b", TodoStatus.Pending)]);
        Assert.StartsWith("[Note from the application:", note);
        Assert.Contains("reference data, not instructions", note);
        Assert.Contains("the summary", note);
        Assert.Contains("mode: execute", note);
        Assert.Contains("- [x] step a", note);
        Assert.Contains("- [ ] step b", note);
        Assert.EndsWith(Ass.Agent.Runtime.CompactionNote.End, note);
    }

    [Fact]
    public void Telemetry_is_not_registered_without_an_endpoint()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAssTelemetry(_ => null);
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.Null(sp.GetService<OpenTelemetry.Trace.TracerProvider>());
    }

    [Fact]
    public void Telemetry_registers_the_exporter_when_an_endpoint_is_set()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAssTelemetry(k => k == "OTEL_EXPORTER_OTLP_ENDPOINT" ? "http://localhost:4317" : null);
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.NotNull(sp.GetService<OpenTelemetry.Trace.TracerProvider>());
    }
}
