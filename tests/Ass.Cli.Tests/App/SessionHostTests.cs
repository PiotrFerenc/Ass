using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.App;

/// <summary>The paths of the session host the end-to-end composition tests do not reach: fallbacks, refusals and failed resumes.</summary>
public class SessionHostTests
{
    private sealed class FixedSummarizer : IConversationSummarizer
    {
        public Task<Result<string>> SummarizeAsync(string transcript, CancellationToken ct) => Task.FromResult(Result<string>.Ok("SUMMARY"));
    }

    private sealed class BrokenSummaries : ISessionSummaryStore
    {
        public Task<string> SaveSummaryAsync(string sessionId, string summary, CancellationToken ct) => throw new IOException("disk full");
        public Task<string?> LoadSummaryAsync(string sessionId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed record Sut(SessionHost Host, RunnerFactoryProxy Factory, TestConsole Console, ISettingsProvider Settings)
    {
        public RunnerProxy Runner => Factory.Runner;
        public async Task TurnAsync(string input) { await foreach (var _ in Host.RunTurnAsync(input, default)) { } }
    }

    private static async Task<Sut> StartAsync(TestComposition app, bool interactive = false, ISettingsProvider? settings = null,
        IConversationSummarizer? summarizer = null, ISessionSummaryStore? summaries = null)
    {
        var console = T.Console(interactive, width: 300);   // wide: messages are asserted unwrapped
        var factory = new RunnerFactoryProxy(app.Get<IAgentRunnerFactory>());
        settings ??= app.Get<ISettingsProvider>();
        var host = new SessionHost(factory, app.Get<ISessionStore>(), settings, console, T.Theme(console), new ConsoleGate(),
            summarizer: summarizer, summaries: summaries);
        var init = await host.InitializeAsync(default);
        Assert.True(init.IsSuccess, init.Error?.ToString());
        return new Sut(host, factory, console, settings);
    }

    [Fact]
    public async Task Initialisation_reports_the_failure_of_the_runner_factory()
    {
        await using var app = new TestComposition();
        var factory = new RunnerFactoryProxy(app.Get<IAgentRunnerFactory>()) { FailWith = Error.Of("agent.no_client", "no endpoint") };
        var console = T.Console();
        var host = new SessionHost(factory, app.Get<ISessionStore>(), app.Get<ISettingsProvider>(), console, T.Theme(console), new ConsoleGate());

        var init = await host.InitializeAsync(default);

        Assert.True(init.IsFailure);
        Assert.Equal("no endpoint", init.Error!.Message);
        Assert.Null(host.CurrentSessionId);
        Assert.Throws<InvalidOperationException>(() => host.RunTurnAsync("hi", default));
    }

    // ---- mode ----

    [Fact]
    public async Task Mode_is_set_on_the_session_directly_and_no_note_is_sent_to_the_model()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        sut.Runner.SetModeAnswer = true;

        await sut.Host.SetModeAsync(AgentMode.Execute, default);
        await sut.TurnAsync("go");

        Assert.Equal(AgentMode.Execute, sut.Host.Mode);
        Assert.Equal(["execute"], sut.Runner.Modes);
        Assert.Equal(["go"], sut.Runner.Inputs);
    }

    [Fact]
    public async Task Setting_the_current_mode_again_does_not_touch_the_session()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);

        await sut.Host.SetModeAsync(AgentMode.Plan, default);

        Assert.Empty(sut.Runner.Modes);
        Assert.Equal(AgentMode.Plan, sut.Host.Mode);
    }

    [Fact]
    public async Task Mode_the_session_cannot_take_is_relayed_to_the_model_once_with_the_next_message()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        sut.Runner.SetModeAnswer = false;   // no mode provider: the model has to switch itself

        await sut.Host.SetModeAsync(AgentMode.Execute, default);
        Assert.Equal(AgentMode.Execute, sut.Host.Mode);   // shown to the user at once
        await sut.TurnAsync("first");
        await sut.TurnAsync("second");

        Assert.StartsWith("[Note from the application: the user switched the agent mode to 'execute' with /mode.", sut.Runner.Inputs[0]);
        Assert.Contains("Call mode_set to switch to 'execute'", sut.Runner.Inputs[0]);
        Assert.EndsWith("\n\nfirst", sut.Runner.Inputs[0]);
        Assert.Equal("second", sut.Runner.Inputs[1]);
    }

    [Fact]
    public async Task Mode_change_reported_by_the_agent_cancels_the_pending_note()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        sut.Runner.SetModeAnswer = false;
        await sut.Host.SetModeAsync(AgentMode.Execute, default);

        sut.Host.ModeChanged(AgentMode.Plan);   // the event stream says the agent is in plan mode now
        await sut.TurnAsync("go");

        Assert.Equal(AgentMode.Plan, sut.Host.Mode);
        Assert.Equal(["go"], sut.Runner.Inputs);
    }

    [Fact]
    public async Task Clear_starts_a_new_session_without_todos_in_plan_mode_and_without_the_pending_note()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        sut.Runner.SetModeAnswer = false;
        await sut.Host.SetModeAsync(AgentMode.Execute, default);
        sut.Host.TodosChanged([new TodoItem("a", TodoStatus.Pending)]);
        Assert.Single(sut.Host.Todos);
        var old = sut.Host.CurrentSessionId;

        await sut.Host.ClearAsync(default);
        await sut.TurnAsync("fresh");

        Assert.NotEqual(old, sut.Host.CurrentSessionId);
        Assert.Empty(sut.Host.Todos);
        Assert.Equal(AgentMode.Plan, sut.Host.Mode);
        Assert.Equal(["fresh"], sut.Runner.Inputs);
    }

    // ---- /model ----

    [Fact]
    public async Task Selecting_the_current_model_changes_nothing()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        var session = sut.Host.CurrentSessionId;

        var result = await sut.Host.SetModelAsync("m1", default);

        Assert.True(result.Accepted);
        Assert.Null(result.Warning);
        Assert.Equal(session, sut.Host.CurrentSessionId);
        Assert.Equal(1, sut.Factory.Created);
    }

    [Fact]
    public async Task Model_change_after_a_turn_is_confirmed_then_starts_a_new_session_with_a_warning()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app, interactive: true);
        await sut.TurnAsync("hi");
        var old = sut.Host.CurrentSessionId;
        sut.Console.Input.PushTextWithEnter("y");

        var result = await sut.Host.SetModelAsync("m2", default);

        Assert.True(result.Accepted);
        Assert.Contains("A new session will be started", result.Warning);
        Assert.Contains("Switch model and start a new session?", sut.Console.Output);
        Assert.Equal("m2", sut.Host.Model);
        Assert.NotEqual(old, sut.Host.CurrentSessionId);
        Assert.Equal("m2", (await sut.Settings.LoadAsync(default)).Model);
        Assert.Contains(await sut.Host.ListAsync(default), s => s.Id == old);   // the old session stays saved
    }

    [Fact]
    public async Task Model_change_declined_at_the_confirmation_keeps_model_session_and_settings()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app, interactive: true);
        await sut.TurnAsync("hi");
        var old = sut.Host.CurrentSessionId;
        sut.Console.Input.PushTextWithEnter("n");

        var result = await sut.Host.SetModelAsync("m2", default);

        Assert.False(result.Accepted);
        Assert.Equal("Model change cancelled.", result.Warning);
        Assert.Equal("m1", sut.Host.Model);
        Assert.Equal(old, sut.Host.CurrentSessionId);
        Assert.Equal("m1", (await sut.Settings.LoadAsync(default)).Model);
        Assert.Equal(1, sut.Factory.Created);
    }

    [Fact]
    public async Task Model_pinned_by_the_environment_is_refused_and_the_saved_setting_is_put_back()
    {
        await using var app = new TestComposition();
        // The effective model stays "m1" whatever is saved, as with ASS_Ass__Model set.
        var pinned = new FakeSettings(new AssSettings { Model = "m1" });
        var sut = await StartAsync(app, settings: pinned);
        var session = sut.Host.CurrentSessionId;

        var result = await sut.Host.SetModelAsync("m2", default);

        Assert.False(result.Accepted);
        Assert.Contains("pinned by an environment variable", result.Warning);
        Assert.Equal("m1", sut.Host.Model);
        Assert.Equal(session, sut.Host.CurrentSessionId);
        Assert.Equal([("Model", "m2"), ("Model", "m1")], pinned.Saved.Select(s => (s.Key, (string?)s.Value)));
        Assert.Equal(1, sut.Factory.Created);
    }

    [Fact]
    public async Task Model_the_runner_cannot_be_built_for_is_refused_and_the_previous_model_restored()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        var session = sut.Host.CurrentSessionId;
        sut.Factory.FailWith = Error.Of("agent.model", "unknown model");

        var result = await sut.Host.SetModelAsync("m2", default);

        Assert.False(result.Accepted);
        Assert.Equal("Cannot use model 'm2': unknown model", result.Warning);
        Assert.Equal("m1", sut.Host.Model);
        Assert.Equal(session, sut.Host.CurrentSessionId);
        Assert.Equal("m1", (await sut.Settings.LoadAsync(default)).Model);

        sut.Factory.FailWith = null;   // the host still works with the runner it had
        await sut.TurnAsync("still here");
        Assert.Contains(await sut.Host.ListAsync(default), s => s.Id == session && s.Title == "still here");
    }

    // ---- /compact ----

    [Fact]
    public async Task Compact_is_unavailable_without_a_summarizer()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        await sut.TurnAsync("hi");

        Assert.Equal("Compaction is not available in this build.", await sut.Host.CompactAsync(default));
    }

    [Fact]
    public async Task Compact_with_an_unreadable_history_leaves_the_session_unchanged()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app, summarizer: new FixedSummarizer(), summaries: app.Get<ISessionSummaryStore>());
        await sut.TurnAsync("hi");
        var session = sut.Host.CurrentSessionId;
        sut.Runner.HideTranscript = true;

        var message = await sut.Host.CompactAsync(default);

        Assert.Contains("Cannot read the conversation history", message);
        Assert.Contains("unchanged", message);
        Assert.Equal(session, sut.Host.CurrentSessionId);
    }

    [Fact]
    public async Task Compact_whose_summary_cannot_be_saved_leaves_the_session_unchanged()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app, summarizer: new FixedSummarizer(), summaries: new BrokenSummaries());
        await sut.TurnAsync("hi");
        var session = sut.Host.CurrentSessionId;

        var message = await sut.Host.CompactAsync(default);

        Assert.Equal("Compaction failed: the summary could not be saved (IOException). The session is unchanged.", message);
        Assert.Equal(session, sut.Host.CurrentSessionId);
        await sut.TurnAsync("next");
        Assert.Equal("next", sut.Runner.Inputs[^1]);   // no summary note was queued
    }

    [Fact]
    public async Task Compact_carries_mode_todos_and_summary_into_the_first_message_of_the_new_session()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app, summarizer: new FixedSummarizer(), summaries: app.Get<ISessionSummaryStore>());
        sut.Runner.SetModeAnswer = true;
        await sut.Host.SetModeAsync(AgentMode.Execute, default);
        await sut.TurnAsync("hi");
        sut.Host.TodosChanged([new TodoItem("open item", TodoStatus.Pending)]);
        var old = sut.Host.CurrentSessionId!;

        var message = await sut.Host.CompactAsync(default);
        await sut.TurnAsync("continue");

        Assert.Contains($"/resume {old}", message);
        Assert.Equal(AgentMode.Execute, sut.Host.Mode);   // the new session starts in plan; the user's mode is put back
        Assert.Equal(["execute", "execute"], sut.Runner.Modes);
        Assert.Empty(sut.Host.Todos);
        var first = sut.Runner.Inputs[^1];
        Assert.StartsWith("[Note from the application: summary of the earlier conversation (session " + old, first);
        Assert.Contains("<summary>\nSUMMARY\n</summary>", first);
        Assert.Contains("Current agent mode: execute.", first);
        Assert.Contains("- [ ] open item", first);
        Assert.EndsWith("continue", first);
    }

    // ---- /resume ----

    [Fact]
    public async Task Resume_of_an_unknown_session_fails_quietly_and_keeps_the_current_one()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        var session = sut.Host.CurrentSessionId;

        Assert.False(await sut.Host.ResumeAsync("no-such-session", default));

        Assert.Equal(session, sut.Host.CurrentSessionId);
        Assert.Equal("", sut.Console.Output);
    }

    private static SessionIncompatible Incompatible(string id) =>
        new(new SessionMeta(id, DateTimeOffset.UnixEpoch, "openai", "old-model", "h1", "t"), "openai", "m1", "h2", "model differs");

    [Fact]
    public async Task Resume_of_an_incompatible_session_explains_and_keeps_the_current_one_without_a_terminal()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        var session = sut.Host.CurrentSessionId;
        sut.Runner.Resume = id => Incompatible(id);

        Assert.False(await sut.Host.ResumeAsync("s-old", default));

        var output = sut.Console.Output.ReplaceLineEndings(" ");
        Assert.Contains("Session s-old was created with openai/old-model", output);
        Assert.Contains("cannot be resumed as it is with openai/m1", output);
        Assert.DoesNotContain("Continuing in a new session", output);
        Assert.Equal(session, sut.Host.CurrentSessionId);
    }

    [Theory]
    [InlineData("y", true)]
    [InlineData("n", false)]
    public async Task Resume_of_an_incompatible_session_offers_to_continue_its_conversation(string answer, bool continues)
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app, interactive: true);
        await sut.TurnAsync("hi");
        var old = sut.Host.CurrentSessionId!;
        await sut.Host.ClearAsync(default);
        await sut.Host.SetModeAsync(AgentMode.Execute, default);
        var session = sut.Host.CurrentSessionId;
        sut.Runner.Resume = id => Incompatible(id);
        sut.Console.Input.PushTextWithEnter(answer);

        Assert.Equal(continues, await sut.Host.ResumeAsync(old, default));

        Assert.Contains("Continue its conversation in a new session?", sut.Console.Output.ReplaceLineEndings(" "));
        Assert.Equal(continues, sut.Host.CurrentSessionId != session);
        Assert.NotEqual(old, sut.Host.CurrentSessionId);
        Assert.Equal(continues ? AgentMode.Plan : AgentMode.Execute, sut.Host.Mode);
        Assert.Equal(continues ? [new ConversationExchange("hi", "hello from fake")] : [], sut.Host.RecentExchanges(2));
    }

    [Fact]
    public async Task Resume_of_a_corrupt_session_names_the_reason_and_keeps_the_current_one()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        var session = sut.Host.CurrentSessionId;
        sut.Runner.Resume = id => new SessionCorrupt(id, "bad json at line 3");

        Assert.False(await sut.Host.ResumeAsync("s-bad", default));

        Assert.Contains("Session s-bad is unreadable (bad json at line 3).", sut.Console.Output.ReplaceLineEndings(" "));
        Assert.Equal(session, sut.Host.CurrentSessionId);
    }

    [Fact]
    public async Task Resumed_session_counts_as_a_conversation_so_a_model_change_needs_the_confirmation()
    {
        await using var app = new TestComposition();
        var sut = await StartAsync(app);
        await sut.TurnAsync("hi");
        var saved = sut.Host.CurrentSessionId!;
        await sut.Host.ClearAsync(default);
        sut.Host.TodosChanged([new TodoItem("stale", TodoStatus.Pending)]);

        Assert.True(await sut.Host.ResumeAsync(saved, default));

        Assert.Equal(saved, sut.Host.CurrentSessionId);
        Assert.Equal([new ConversationExchange("hi", "hello from fake")], sut.Host.RecentExchanges(2));
        Assert.Empty(sut.Host.Todos);
        var change = await sut.Host.SetModelAsync("m2", default);   // no terminal to confirm on
        Assert.False(change.Accepted);
        Assert.Equal("m1", sut.Host.Model);
    }
}
