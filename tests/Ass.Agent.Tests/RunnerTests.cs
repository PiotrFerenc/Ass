using Ass.Agent.Runtime;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class RunnerTests
{
    private static (AgentRunner Runner, FakeChatClient Client, MemorySessionStore Store, RecordingHooks Hooks, Harness.Counter Counter, TempDir Dir) Make(
        IApprovalHandler approvals, string config = "cfg1", string model = "m")
    {
        var dir = new TempDir();
        var client = new FakeChatClient();
        var counter = new Harness.Counter();
        var agent = Harness.BuildAgent(client, dir.Path, [Harness.WriteTool(counter), Harness.ReadTool()]);
        var store = new MemorySessionStore();
        var hooks = new RecordingHooks();
        return (new AgentRunner(agent, "fake", model, config, store, approvals, hooks), client, store, hooks, counter, dir);
    }

    [Fact]
    public async Task Session_title_ignores_the_mode_switch_note()
    {
        var (runner, client, store, _, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        client.Say("ok");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session,
            "[Note from the application: the user switched the agent mode to 'execute' with /mode. Call mode_set to switch to 'execute' before continuing.]\n\nfix the build", default));

        Assert.Equal("fix the build", Assert.Single(store.Items.Values).Meta.Title);
    }

    [Fact]
    public async Task Sub_agent_tokens_are_added_to_the_turn_usage_but_not_to_the_context_fill()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var subUsage = new Ass.Agent.Tools.SubAgentUsage();
        // Stands in for the delegate tool: its model calls report their usage to the accumulator, the tool result is only text.
        var subAgent = AIFunctionFactory.Create((string question) =>
        {
            subUsage.Add(new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 50 });
            subUsage.Add(new UsageDetails { InputTokenCount = 2000, OutputTokenCount = 70, CachedInputTokenCount = 1500 });
            return "found";
        }, "delegate", "Delegates");
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [subAgent]), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(),
            subAgentUsage: subUsage);
        client.Call("delegate", new Dictionary<string, object?> { ["question"] = "where?" }).Say("done").Say("again");
        var session = await runner.NewSessionAsync(default);

        var done = Assert.IsType<TurnCompleted>((await Harness.Collect(runner.RunTurnAsync(session, "hi", default)))[^1]);

        // The scripted main agent reports 10 in / 5 out for its one answer with usage.
        Assert.Equal((3010L, 125L, 10L, 3120L), (done.InputTokens!.Value, done.OutputTokens!.Value, done.LastInputTokens!.Value, done.SubAgentTokens!.Value));

        Assert.Equal((1500L, 3), (done.CachedInputTokens!.Value, done.ModelCalls));   // one main call with usage + two sub-agent calls

        // Taken once: the next turn without a sub-agent call reports only its own usage.
        var next = Assert.IsType<TurnCompleted>((await Harness.Collect(runner.RunTurnAsync(session, "more", default)))[^1]);
        Assert.Equal((10L, 5L), (next.InputTokens!.Value, next.OutputTokens!.Value));
        Assert.Null(next.SubAgentTokens);
    }

    [Fact]
    public async Task A_sub_agent_call_that_completes_after_its_cancelled_turn_is_late_usage_and_never_part_of_the_next_turn()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var subUsage = new Ass.Agent.Tools.SubAgentUsage();
        var late = new List<(long In, long Out, long Cached, int Calls)>();
        subUsage.LateSink = (i, o, c, n) => late.Add((i, o, c, n));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<UsageDetails>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? inFlight = null;
        // Stands in for the delegate tool: one model call completed, a second one is in flight when the user presses Ctrl+C and
        // its response arrives only after the runner has closed the turn.
        var subAgent = AIFunctionFactory.Create(async (string question, CancellationToken ct) =>
        {
            var run = subUsage.Begin();
            run.Add(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 });
            inFlight = Task.Run(async () => run.Add(await response.Task));
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        }, "delegate", "Delegates");
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [subAgent]), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(),
            subAgentUsage: subUsage);
        client.Call("delegate", new Dictionary<string, object?> { ["question"] = "where?" });
        using var cts = new CancellationTokenSource();

        var turn = Harness.Collect(runner.RunTurnAsync(await runner.NewSessionAsync(default), "hi", cts.Token));
        await started.Task;
        cts.Cancel();
        var cancelled = Assert.IsType<TurnCompleted>((await turn)[^1]);

        // The cancelled turn reports what was known when it closed: the one completed sub-agent call.
        Assert.True(cancelled.Cancelled);
        Assert.Equal((100L, 10L, 110L, 1), (cancelled.InputTokens!.Value, cancelled.OutputTokens!.Value, cancelled.SubAgentTokens!.Value, cancelled.ModelCalls));
        Assert.Empty(late);

        response.SetResult(new UsageDetails { InputTokenCount = 2000, OutputTokenCount = 70, CachedInputTokenCount = 1500 });
        await inFlight!;

        // Known now, counted now: no further turn is needed for the tokens to reach the session totals.
        Assert.Equal([(2000L, 70L, 1500L, 1)], late);

        client.Say("again");
        var next = Assert.IsType<TurnCompleted>((await Harness.Collect(runner.RunTurnAsync(await runner.NewSessionAsync(default), "more", default)))[^1]);
        Assert.Equal((10L, 5L, 1), (next.InputTokens!.Value, next.OutputTokens!.Value, next.ModelCalls));
        Assert.Null(next.SubAgentTokens);
        Assert.Single(late);                                   // exactly once
        Assert.Equal((0L, 0L, 0L, 0), subUsage.TakeLate());    // and nothing is left waiting
    }

    [Fact]
    public async Task Each_turn_reports_only_the_sub_agent_usage_of_its_own_delegate_calls()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var subUsage = new Ass.Agent.Tools.SubAgentUsage();
        var late = 0;
        subUsage.LateSink = (_, _, _, _) => late++;
        var calls = 0;
        var subAgent = AIFunctionFactory.Create((string question) =>
        {
            var run = subUsage.Begin();
            run.Add(++calls == 1 ? new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 50 } : new UsageDetails { InputTokenCount = 400, OutputTokenCount = 30 });
            return "found";
        }, "delegate", "Delegates");
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [subAgent]), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(),
            subAgentUsage: subUsage);
        var session = await runner.NewSessionAsync(default);

        client.Call("delegate", new Dictionary<string, object?> { ["question"] = "one" }).Say("done");
        var first = Assert.IsType<TurnCompleted>((await Harness.Collect(runner.RunTurnAsync(session, "hi", default)))[^1]);
        client.Call("delegate", new Dictionary<string, object?> { ["question"] = "two" }).Say("done");
        var second = Assert.IsType<TurnCompleted>((await Harness.Collect(runner.RunTurnAsync(session, "more", default)))[^1]);

        Assert.Equal((1010L, 55L, 1050L, 2), (first.InputTokens!.Value, first.OutputTokens!.Value, first.SubAgentTokens!.Value, first.ModelCalls));
        Assert.Equal((410L, 35L, 430L, 2), (second.InputTokens!.Value, second.OutputTokens!.Value, second.SubAgentTokens!.Value, second.ModelCalls));
        Assert.Equal((10L, 10L), (first.LastInputTokens!.Value, second.LastInputTokens!.Value));   // context fill: the main agent's last call only
        Assert.Equal(0, late);
    }

    [Fact]
    public async Task Cached_input_tokens_and_model_calls_are_carried_to_turn_completed()
    {
        var (runner, client, _, _, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        ChatResponse Answer(string text, UsageDetails usage) => new(new ChatMessage(ChatRole.Assistant, text) { MessageId = Guid.NewGuid().ToString("N") })
            { ResponseId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop, Usage = usage };
        client.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("r1", "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" })]))
            { Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 10 } });                    // first call: nothing cached yet
        client.Enqueue(_ => Answer("done", new UsageDetails { InputTokenCount = 1200, OutputTokenCount = 20, CachedInputTokenCount = 900 }));
        var session = await runner.NewSessionAsync(default);

        var done = Assert.IsType<TurnCompleted>((await Harness.Collect(runner.RunTurnAsync(session, "hi", default)))[^1]);

        Assert.Equal((2200L, 30L, 1200L, 900L, 2), (done.InputTokens!.Value, done.OutputTokens!.Value, done.LastInputTokens!.Value, done.CachedInputTokens!.Value, done.ModelCalls));
    }

    [Fact]
    public void Cached_input_is_read_from_the_typed_counter_or_from_additional_counts()
    {
        Assert.Equal(0, TokenUsage.CachedInput(null));
        Assert.Equal(0, TokenUsage.CachedInput(new UsageDetails { InputTokenCount = 10 }));
        Assert.Equal(7, TokenUsage.CachedInput(new UsageDetails { CachedInputTokenCount = 7 }));
        Assert.Equal(5, TokenUsage.CachedInput(new UsageDetails { AdditionalCounts = new() { ["InputTokenDetails.AudioTokenCount"] = 1, ["InputTokenDetails.CachedTokenCount"] = 5 } }));
        // The typed counter wins when both are present.
        Assert.Equal(7, TokenUsage.CachedInput(new UsageDetails { CachedInputTokenCount = 7, AdditionalCounts = new() { ["InputTokenDetails.CachedTokenCount"] = 5 } }));
    }

    [Fact]
    public async Task Text_turn_streams_deltas_persists_and_calls_hooks()
    {
        var (runner, client, store, hooks, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        client.Say("Hello there");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "hi", default));

        Assert.Contains(events, e => e is TextDelta t && t.Text.Contains("Hello"));
        var done = Assert.IsType<TurnCompleted>(events[^1]);
        Assert.False(done.Cancelled);
        Assert.Equal(1, hooks.Begin);
        Assert.Equal(1, hooks.End);
        var saved = Assert.Single(store.Items.Values);
        Assert.Equal("cfg1", saved.Meta.ConfigHash);
        Assert.Equal("hi", saved.Meta.Title);
        Assert.Equal(session.Id, saved.Meta.Id);
    }

    [Fact]
    public async Task Non_approval_tool_runs_without_asking_and_emits_tool_events()
    {
        var approvals = new ScriptedApprovals();
        var (runner, client, _, _, _, dir) = Make(approvals);
        using var _d = dir;
        client.Call("read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }, "c1").Say("done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "read it", default));

        Assert.Empty(approvals.Seen);
        Assert.Contains(events, e => e is ToolCallStarted { ToolName: "read_file" });
        Assert.Contains(events, e => e is ToolCallCompleted { ToolName: "read_file", Result: not null } c && c.Result!.Contains("content of a.cs"));
    }

    [Fact]
    public async Task Approval_accepted_executes_tool()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Approve);
        var (runner, client, _, _, counter, dir) = Make(approvals);
        using var _d = dir;
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = "x.cs" }, "c1").Say("all done");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "write", default));

        var req = Assert.Single(approvals.Seen);
        Assert.Equal("write_file", req.ToolName);
        Assert.Equal("x.cs", req.Arguments!["path"]?.ToString());
        Assert.Equal(1, counter.Writes);
        Assert.Contains(events, e => e is ApprovalRequested);
        Assert.Contains(events, e => e is ApprovalResolved { Decision: ApprovalDecision.Approve });
        Assert.Contains(events, e => e is TextDelta t && t.Text.Contains("all done"));
    }

    [Fact]
    public async Task Approval_rejected_does_not_execute_tool()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Reject);
        var (runner, client, _, _, counter, dir) = Make(approvals);
        using var _d = dir;
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = "x.cs" }, "c1").Say("ok, skipped");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "write", default));

        Assert.Equal(0, counter.Writes);
        Assert.Single(approvals.Seen);
        Assert.IsType<TurnCompleted>(events[^1]);
        Assert.DoesNotContain(events, e => e is TurnError);
    }

    [Fact]
    public async Task Always_allow_creates_standing_rule_so_next_call_is_not_asked()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.AlwaysApproveTool);
        var (runner, client, _, _, counter, dir) = Make(approvals);
        using var _d = dir;
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = "a.cs" }, "c1").Say("first done")
              .Call("write_file", new Dictionary<string, object?> { ["path"] = "b.cs" }, "c2").Say("second done");
        var session = await runner.NewSessionAsync(default);

        await Harness.Collect(runner.RunTurnAsync(session, "one", default));
        await Harness.Collect(runner.RunTurnAsync(session, "two", default));

        Assert.Single(approvals.Seen);
        Assert.Equal(2, counter.Writes);
    }

    [Fact]
    public async Task Cancellation_yields_cancelled_turn_completed()
    {
        var (runner, client, store, _, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        using var cts = new CancellationTokenSource();
        client.Enqueue(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "go", cts.Token));

        Assert.True(Assert.IsType<TurnCompleted>(events[^1]).Cancelled);
        Assert.Single(store.Items);
    }

    [Fact]
    public async Task Model_failure_yields_error_event_then_completed()
    {
        var (runner, client, _, hooks, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        client.Enqueue(_ => throw new InvalidOperationException("boom"));
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "go", default));

        Assert.Contains(events, e => e is TurnError { Error.Code: "agent.turn_failed" });
        Assert.IsType<TurnCompleted>(events[^1]);
        Assert.Equal(1, hooks.End);
    }

    [Fact]
    public async Task Resume_restores_conversation_history()
    {
        var (runner, client, store, _, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        client.Say("first answer").Say("second answer");
        var session = await runner.NewSessionAsync(default);
        await Harness.Collect(runner.RunTurnAsync(session, "question one", default));

        var outcome = await runner.ResumeSessionAsync(session.Id, default);
        var opened = Assert.IsType<SessionOpened>(outcome);
        var ev2 = await Harness.Collect(runner.RunTurnAsync(opened.Handle, "question two", default));
        Assert.DoesNotContain(ev2, e => e is TurnError);

        var lastRequest = client.Requests[^1];
        var texts = lastRequest.Select(m => m.Text).ToList();
        Assert.Contains(texts, t => t.Contains("question one"));
        Assert.Contains(texts, t => t.Contains("first answer"));
        Assert.Contains(texts, t => t.Contains("question two"));
    }

    [Fact]
    public async Task Plain_turns_with_unchanged_todo_list_keep_full_history()
    {
        // Regression guard for the MAF 1.29.0 compaction/todo interaction (see AgentFeatureOptions).
        var (runner, client, _, _, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        client.Say("a1").Say("a2").Say("a3");
        var session = await runner.NewSessionAsync(default);
        foreach (var q in new[] { "q1", "q2", "q3" })
            await Harness.Collect(runner.RunTurnAsync(session, q, default));

        Assert.Contains("user:q1", client.Snapshots[2]);
        Assert.Contains("assistant:a1", client.Snapshots[2]);
        Assert.Contains("assistant:a2", client.Snapshots[2]);
        Assert.Contains("user:q3", client.Snapshots[2]);
    }

    [Fact]
    public async Task Resume_with_different_config_is_incompatible()
    {
        var (runner, client, store, _, _, dir) = Make(new ScriptedApprovals(), config: "cfg1");
        using var _d = dir;
        client.Say("x");
        var session = await runner.NewSessionAsync(default);
        await Harness.Collect(runner.RunTurnAsync(session, "hi", default));

        var other = new AgentRunner(Harness.BuildAgent(client, dir.Path, []), "fake", "m", "cfg2", store, new ScriptedApprovals(), new RecordingHooks());
        var outcome = await other.ResumeSessionAsync(session.Id, default);

        var inc = Assert.IsType<SessionIncompatible>(outcome);
        Assert.Equal("cfg1", inc.Stored.ConfigHash);
        Assert.Equal("cfg2", inc.CurrentConfigHash);

        var otherModel = new AgentRunner(Harness.BuildAgent(client, dir.Path, []), "fake", "other-model", "cfg1", store, new ScriptedApprovals(), new RecordingHooks());
        Assert.IsType<SessionIncompatible>(await otherModel.ResumeSessionAsync(session.Id, default));
    }

    [Fact]
    public async Task Resume_unknown_or_corrupt_session()
    {
        var (runner, _, store, _, _, dir) = Make(new ScriptedApprovals());
        using var _d = dir;
        Assert.IsType<SessionNotFound>(await runner.ResumeSessionAsync("nope", default));
        store.Items["bad"] = (new SessionMeta("bad", DateTimeOffset.UtcNow, "fake", "m", "cfg1", null), "{ not json");
        Assert.IsType<SessionCorrupt>(await runner.ResumeSessionAsync("bad", default));
    }

    [Fact]
    public async Task Todo_tool_emits_TodoUpdated_and_mode_set_emits_ModeChanged()
    {
        var (runner, client, _, _, _, dir) = Make(new ScriptedApprovals(ApprovalDecision.Approve)); // mode_set to execute now needs the user's approval
        using var _d = dir;
        client.Call("todos_add", new Dictionary<string, object?> { ["todos"] = new[] { new Dictionary<string, object?> { ["title"] = "step 1" } } }, "t1")
              .Call("mode_set", new Dictionary<string, object?> { ["mode"] = "execute" }, "m1")
              .Say("ok");
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "plan", default));

        var todo = events.OfType<TodoUpdated>().FirstOrDefault();
        Assert.NotNull(todo);
        Assert.Contains(todo!.Items, i => i.Title == "step 1");
        Assert.Contains(events, e => e is ModeChanged { Mode: "execute" });
    }
}
