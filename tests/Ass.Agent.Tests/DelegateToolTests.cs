using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class DelegateToolTests
{
    private static string Run(ToolHost host, FakeChatClient client, params (string, object?)[] args)
    {
        host.Services.GetRequiredService<SubAgentHost>().Client = client;
        return host.Call("delegate", args).GetAwaiter().GetResult();
    }

    [Fact]
    public void Tool_is_listed_read_only_and_needs_no_approval()
    {
        using var host = new ToolHost();
        Assert.Contains("delegate", ToolNames.All);
        Assert.DoesNotContain("delegate", ToolNames.AlwaysApproval);
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "delegate"));
    }

    [Fact]
    public void Every_profile_is_read_only_and_cannot_delegate_further()
    {
        using var host = new ToolHost();
        string[] forbidden = [..ToolNames.AlwaysApproval, ToolNames.RunShell, ToolNames.Delegate, ToolNames.BuildProject, ToolNames.RunTests];
        Assert.All(SubAgentProfile.All, p =>
        {
            Assert.Empty(p.AllowedTools.Intersect(forbidden));
            var selected = SubAgent.SelectTools(host.Tools, p.AllowedTools).Select(t => t.Name).ToList();
            Assert.Contains("read_file", selected);
            Assert.Contains("git_diff", selected);
        });
    }

    [Fact]
    public void An_approval_gated_tool_is_dropped_even_when_it_is_on_the_allow_list()
    {
        using var host = new ToolHost();
        var selected = SubAgent.SelectTools(host.Tools, new HashSet<string> { "read_file", "write_file", "run_shell" });
        Assert.Equal(["read_file"], selected.Select(t => t.Name));
    }

    [Fact]
    public void A_sub_agent_that_calls_a_tool_it_was_not_given_changes_nothing()
    {
        using var host = new ToolHost();
        var client = new FakeChatClient().Call("write_file", new Dictionary<string, object?> { ["path"] = "a.txt", ["content"] = "x" }).Say("could not write");
        Assert.StartsWith("could not write", Run(host, client, ("task", "write a file")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.Dir.Path));
    }

    [Fact]
    public void The_profile_decides_instructions_tools_and_limits()
    {
        using var host = new ToolHost();
        var client = new FakeChatClient().Say(new string('a', 2500));
        var text = Run(host, client, ("task", "review the change"), ("profile", "Review"), ("context", "adds a cache"), ("expected_output", "a list of defects"));
        Assert.DoesNotContain("[answer truncated]", text);   // more room than research has
        Assert.Equal(SubAgentProfile.Review.MaxOutputTokens, client.Options[0]!.MaxOutputTokens);
        Assert.Contains("get_diagnostics", client.Options[0]!.Tools!.Select(t => t.Name));
        Assert.Equal(SubAgentProfile.Review.Instructions, client.Requests[0][0].Text);
        Assert.Equal("review the change\n\nContext from the calling agent:\nadds a cache\n\nExpected output:\na list of defects", client.Requests[0][1].Text);

        var research = new FakeChatClient().Say("ok");
        Run(host, research, ("task", "q"));
        Assert.Equal(SubAgentProfile.Research.Instructions, research.Requests[0][0].Text);
        Assert.Equal("q", research.Requests[0][1].Text);
    }

    [Fact]
    public void An_unknown_profile_is_an_error_that_names_the_known_ones_and_starts_nothing()
    {
        using var host = new ToolHost();
        var client = new FakeChatClient().Say("never");
        Assert.Equal("ERROR [delegate.failed]: unknown profile 'edit'; use one of: research, review.", Run(host, client, ("task", "q"), ("profile", "edit")));
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void Delegations_per_turn_are_limited_and_the_next_turn_starts_from_zero()
    {
        using var host = new ToolHost();
        var client = new FakeChatClient();
        for (var i = 0; i <= SubAgent.MaxRunsPerTurn; i++) client.Say("ok");
        for (var i = 0; i < SubAgent.MaxRunsPerTurn; i++) Assert.StartsWith("ok", Run(host, client, ("task", "q")));
        Assert.Contains($"limit of {SubAgent.MaxRunsPerTurn} delegations", Run(host, client, ("task", "q")));
        Assert.Equal(SubAgent.MaxRunsPerTurn, client.Requests.Count);

        host.Services.GetRequiredService<SubAgentHost>().Usage.Take();   // the runner closes the turn
        Assert.StartsWith("ok", Run(host, client, ("task", "q")));
    }

    [Fact]
    public async Task In_a_plan_mode_turn_the_runner_reports_each_step_under_the_delegate_call()
    {
        using var host = new ToolHost();
        var subAgents = host.Services.GetRequiredService<SubAgentHost>();
        subAgents.Client = new FakeChatClient().Call("grep", new Dictionary<string, object?> { ["pattern"] = "x" }).Say("Found in src/A.cs:12");
        var main = new FakeChatClient().Call("delegate", new Dictionary<string, object?> { ["task"] = "where is x?" }, "d1").Say("done");
        var runner = new AgentRunner(Harness.BuildAgent(main, host.Dir.Path, [host.Tools.Single(t => t.Name == "delegate")]), "fake", "m", "cfg", new MemorySessionStore(),
            new ScriptedApprovals(), new RecordingHooks(), subAgentUsage: subAgents.Usage, subAgentProgress: subAgents.Progress);

        var events = new List<AgentEvent>();
        await foreach (var e in runner.RunTurnAsync(await runner.NewSessionAsync(default), "go", default)) events.Add(e);

        Assert.DoesNotContain(events, e => e is ApprovalRequested or TurnError);
        var step = Assert.Single(events.OfType<SubAgentActivity>());
        Assert.Equal(("d1", "grep", "x"), (step.ParentCallId, step.ToolName, step.Arguments!["pattern"]?.ToString()));
        var order = events.Where(e => e is ToolCallStarted or SubAgentActivity or ToolCallCompleted).Select(e => e.GetType().Name);
        Assert.Equal([nameof(ToolCallStarted), nameof(SubAgentActivity), nameof(ToolCallCompleted)], order);
        Assert.StartsWith("Found in src/A.cs:12", events.OfType<ToolCallCompleted>().Single().Result);
        Assert.True(events.OfType<TurnCompleted>().Single().SubAgentTokens > 0);
    }

    [Fact]
    public void Scripted_sub_agent_uses_only_read_only_tools_and_returns_its_answer()
    {
        using var host = new ToolHost();
        var client = new FakeChatClient().Call("grep", new Dictionary<string, object?> { ["pattern"] = "x" }).Say("Found in src/A.cs:12");
        var text = Run(host, client, ("task", "where is x?"), ("context", "Start in src/**"));
        Assert.StartsWith("Found in src/A.cs:12", text);
        Assert.Equal(2, client.Requests.Count);
        var offered = client.Options[0]!.Tools!.Select(t => t.Name).ToList();
        Assert.DoesNotContain("write_file", offered);
        Assert.DoesNotContain("run_shell", offered);
        Assert.DoesNotContain("delegate", offered);
        Assert.Contains("Context from the calling agent: Start in src/**", client.Snapshots[0]);
        Assert.Equal(SubAgentProfile.Research.MaxOutputTokens, client.Options[0]!.MaxOutputTokens);
    }

    [Fact]
    public void Usage_of_every_sub_agent_call_is_reported_to_the_holder()
    {
        using var host = new ToolHost();
        var holder = host.Services.GetRequiredService<SubAgentHost>();
        holder.Usage.Take();
        var client = new FakeChatClient()
            .Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("g1", "grep", new Dictionary<string, object?> { ["pattern"] = "x" })]))
                { Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 7, CachedInputTokenCount = 60 } })
            .Say("Found in src/A.cs:12");   // 10 in / 5 out
        Run(host, client, ("task", "where is x?"));
        Assert.Equal((110L, 12L, 60L, 2), holder.Usage.Take());
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.Take());   // taking resets
    }

    [Fact]
    public async Task Usage_spent_before_a_timeout_and_by_the_closing_call_is_still_reported()
    {
        using var host = new ToolHost();
        var holder = new SubAgentHost { Client = new SlowAfterFirstFinding(hang: true, firstUsage: new UsageDetails { InputTokenCount = 300, OutputTokenCount = 20 },
            finalUsage: new UsageDetails { InputTokenCount = 400, OutputTokenCount = 30, TotalTokenCount = 430 }) };
        var agent = new SubAgent(host.Services, holder) { Timeout = TimeSpan.FromMilliseconds(150) };

        var text = await agent.RunAsync(new("where is x?"), CancellationToken.None);

        Assert.Contains("[delegate used 430 tokens]", text);
        Assert.Equal((700L, 50L, 0L, 2), holder.Usage.Take());
    }

    /// <summary>
    /// First answers with a tool call, then hangs until cancelled; the closing call (tools switched off) announces itself and waits for
    /// the test to hand out its response, so the test decides what happens while that call is in flight.
    /// </summary>
    private sealed class GatedClosingCall(TaskCompletionSource closingStarted, TaskCompletionSource<ChatResponse> closing) : IChatClient
    {
        private int _requests;
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            if (options?.ToolMode is NoneChatToolMode) { closingStarted.SetResult(); return await closing.Task; }
            if (Interlocked.Increment(ref _requests) > 1) await Task.Delay(Timeout.Infinite, ct);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("g1", "grep", new Dictionary<string, object?> { ["pattern"] = "x" })]))
                { Usage = new UsageDetails { InputTokenCount = 300, OutputTokenCount = 20 } };
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly ChatResponse ClosingAnswer = new(new ChatMessage(ChatRole.Assistant, "Found so far: src/A.cs:3"))
        { Usage = new UsageDetails { InputTokenCount = 400, OutputTokenCount = 30, TotalTokenCount = 430 } };

    [Fact]
    public async Task The_closing_call_after_a_timeout_is_recorded_before_the_tool_returns_so_it_belongs_to_the_turn_that_asked()
    {
        using var host = new ToolHost();
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new SubAgentHost { Client = new GatedClosingCall(closingStarted, closing) };
        var agent = new SubAgent(host.Services, holder) { Timeout = TimeSpan.FromMilliseconds(100) };

        var run = agent.RunAsync(new("where is x?"), CancellationToken.None);
        await closingStarted.Task;

        // While the closing call is in flight the tool call has not returned: the main agent is still waiting for it, so the runner
        // cannot reach the end of the turn. That is what closes the window in the normal path.
        Assert.False(run.IsCompleted);
        closing.SetResult(ClosingAnswer);
        Assert.Contains("[delegate used 430 tokens]", await run);

        Assert.Equal((700L, 50L, 0L, 2), holder.Usage.Take());   // already recorded when the tool result exists
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.TakeLate());
    }

    [Fact]
    public async Task A_closing_call_that_outlives_its_turn_reports_late_and_not_with_the_next_turn()
    {
        using var host = new ToolHost();
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new SubAgentHost { Client = new GatedClosingCall(closingStarted, closing) };
        var agent = new SubAgent(host.Services, holder) { Timeout = TimeSpan.FromMilliseconds(100) };

        var run = agent.RunAsync(new("where is x?"), CancellationToken.None);
        await closingStarted.Task;
        Assert.Equal((300L, 20L, 0L, 1), holder.Usage.Take());   // the turn is closed under the call (what the runner does when a turn is abandoned)
        closing.SetResult(ClosingAnswer);
        await run;

        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.Take());      // the next turn starts clean
        Assert.Equal((400L, 30L, 0L, 1), holder.Usage.TakeLate());
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.TakeLate());
    }

    /// <summary>Does not react to cancellation: the response comes whenever the test hands it out (a request the endpoint had already answered).</summary>
    private sealed class DeafClient(TaskCompletionSource started, TaskCompletionSource<ChatResponse> response) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            started.TrySetResult();
            return response.Task;
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task A_model_call_in_flight_when_the_turn_is_cancelled_reports_late_when_it_completes_after_the_turn_was_closed()
    {
        using var host = new ToolHost();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new SubAgentHost { Client = new DeafClient(started, response) };
        var late = new List<(long In, long Out, long Cached, int Calls)>();
        holder.Usage.LateSink = (i, o, c, n) => late.Add((i, o, c, n));
        var agent = new SubAgent(host.Services, holder);
        using var cts = new CancellationTokenSource();

        var run = agent.RunAsync(new("where is x?"), cts.Token);
        await started.Task;
        cts.Cancel();                                            // Ctrl+C
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.Take());      // the runner closes the cancelled turn: nothing known yet
        response.SetResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer")) { Usage = new UsageDetails { InputTokenCount = 500, OutputTokenCount = 40, CachedInputTokenCount = 200 } });
        try { await run; } catch (OperationCanceledException) { /* either outcome is fine: the answer is of no use any more */ }

        Assert.Equal([(500L, 40L, 200L, 1)], late);
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.Take());
    }

    [Fact]
    public void Usage_of_a_discarded_session_is_dropped_whether_it_is_pending_or_still_in_flight()
    {
        var usage = new SubAgentUsage();
        var one = new UsageDetails { InputTokenCount = 7, OutputTokenCount = 3 };
        var abandoned = usage.Begin();
        usage.Take();
        abandoned.Add(one);                                      // late, nobody listening: waits
        var inFlight = usage.Begin();
        inFlight.Add(one);                                       // open turn of the old session

        usage.Discard();
        var delivered = 0;
        usage.LateSink = (_, _, _, _) => delivered++;
        abandoned.Add(one);
        inFlight.Add(one);

        Assert.Equal(0, delivered);
        Assert.Equal((0L, 0L, 0L, 0), usage.Take());
        Assert.Equal((0L, 0L, 0L, 0), usage.TakeLate());

        usage.Begin().Add(one);                                  // the new session counts normally
        Assert.Equal((7L, 3L, 0L, 1), usage.Take());
    }

    [Fact]
    public void Late_usage_that_waited_for_a_sink_is_delivered_once_when_one_is_attached()
    {
        var usage = new SubAgentUsage();
        var run = usage.Begin();
        usage.Take();
        run.Add(new UsageDetails { InputTokenCount = 7, OutputTokenCount = 3, CachedInputTokenCount = 2 });
        run.Add(new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 });
        var got = new List<(long, long, long, int)>();

        usage.LateSink = (i, o, c, n) => got.Add((i, o, c, n));

        Assert.Equal([(8L, 4L, 2L, 2)], got);
        Assert.Equal((0L, 0L, 0L, 0), usage.TakeLate());
    }

    [Fact]
    public async Task Concurrent_adds_while_turns_are_being_closed_are_counted_exactly_once()
    {
        const int writers = 8, perWriter = 20_000;
        var usage = new SubAgentUsage();
        long lateIn = 0, lateOut = 0, lateCalls = 0;
        usage.LateSink = (i, o, _, n) => { lateIn += i; lateOut += o; lateCalls += n; };   // called under the accumulator's lock
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adding = Task.WhenAll(Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
        {
            await go.Task;
            for (var i = 0; i < perWriter; i++)
            {
                var run = usage.Begin();                         // a turn may be closed between these two lines: then the add is late
                run.Add(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 1 });
            }
        })));

        long turnIn = 0, turnOut = 0, turnCalls = 0;
        void Close() { var t = usage.Take(); turnIn += t.InputTokens; turnOut += t.OutputTokens; turnCalls += t.Calls; }
        go.SetResult();
        while (!adding.IsCompleted) Close();
        await adding;
        Close();

        const long total = writers * perWriter;
        Assert.Equal((3 * total, total, total), (turnIn + Volatile.Read(ref lateIn), turnOut + Volatile.Read(ref lateOut), turnCalls + Volatile.Read(ref lateCalls)));
        Assert.Equal((0L, 0L, 0L, 0), usage.TakeLate());
    }

    [Fact]
    public void Long_answers_are_truncated()
    {
        using var host = new ToolHost();
        var text = Run(host, new FakeChatClient().Say(new string('a', 5000)), ("task", "q"));
        Assert.Contains("[answer truncated]", text);
        Assert.True(text.Length < 1700);
    }

    [Fact]
    public void Failures_become_error_text()
    {
        using var host = new ToolHost();
        Assert.StartsWith("ERROR [delegate.failed]", Run(host, new FakeChatClient(), ("task", "q"))); // script exhausted -> throws inside
        Assert.StartsWith("ERROR [delegate.failed]", Run(host, new FakeChatClient(), ("task", " ")));
    }

    [Fact]
    public async Task Without_client_the_tool_reports_an_error()
    {
        using var host = new ToolHost();
        Assert.StartsWith("ERROR [delegate.failed]", await host.Call("delegate", ("task", "q")));
    }

    [Fact]
    public async Task Timeout_returns_error_and_caller_cancellation_propagates()
    {
        using var host = new ToolHost();
        var agent = new SubAgent(host.Services, new SubAgentHost { Client = new HangingClient() }) { Timeout = TimeSpan.FromMilliseconds(100) };
        Assert.Contains("timed out", await agent.RunAsync(new("q"), CancellationToken.None));
        using var cts = new CancellationTokenSource();
        var agent2 = new SubAgent(host.Services, new SubAgentHost { Client = new HangingClient() });
        var task = agent2.RunAsync(new("q"), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    /// <summary>First answers with a tool call, then hangs (or keeps calling tools); a request with tool calls switched off gets the closing answer.</summary>
    private sealed class SlowAfterFirstFinding(bool hang, string? final = "Found so far: src/A.cs:3", UsageDetails? firstUsage = null, UsageDetails? finalUsage = null) : IChatClient
    {
        public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            Requests.Add((list, options));
            if (options?.ToolMode is NoneChatToolMode)
                return final is null ? throw new InvalidOperationException("boom") : new ChatResponse(new ChatMessage(ChatRole.Assistant, final)) { Usage = finalUsage ?? new UsageDetails { TotalTokenCount = 42 } };
            if (Requests.Count > 1 && hang) await Task.Delay(Timeout.Infinite, ct);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("g" + Requests.Count, "grep", new Dictionary<string, object?> { ["pattern"] = "x" + Requests.Count })])) { Usage = firstUsage };
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task On_timeout_the_findings_so_far_are_turned_into_an_answer_by_one_call_without_tools()
    {
        using var host = new ToolHost();
        var client = new SlowAfterFirstFinding(hang: true);
        var agent = new SubAgent(host.Services, new SubAgentHost { Client = client }) { Timeout = TimeSpan.FromMilliseconds(150) };

        var text = await agent.RunAsync(new("where is x?"), CancellationToken.None);

        Assert.StartsWith("Found so far: src/A.cs:3", text);
        Assert.Contains("timed out after 0s; this answer is based only on what was found until then", text);
        Assert.Contains("[delegate used 42 tokens]", text);
        Assert.DoesNotContain("ERROR", text);
        var (messages, options) = client.Requests[^1];
        Assert.IsType<NoneChatToolMode>(options!.ToolMode);                       // no further tool calls possible
        Assert.Equal(SubAgentProfile.Research.MaxOutputTokens, options.MaxOutputTokens);
        Assert.Contains(messages, m => m.Contents.Any(c => c is FunctionResultContent));   // the grep result found before the timeout
        Assert.Equal(SubAgent.FinalAnswerRequest, messages[^1].Text);
        Assert.Equal(ChatRole.System, messages[0].Role);
        Assert.False(client.Disposed);                                             // the shared client of the main agent stays usable
    }

    [Fact]
    public async Task Running_out_of_iterations_also_ends_with_an_answer_from_the_findings()
    {
        using var host = new ToolHost();
        var client = new SlowAfterFirstFinding(hang: false);
        var agent = new SubAgent(host.Services, new SubAgentHost { Client = client });

        var text = await agent.RunAsync(new("where is x?"), CancellationToken.None);

        Assert.StartsWith("Found so far: src/A.cs:3", text);
        Assert.Contains($"reached the limit of {SubAgentProfile.Research.MaxIterations} iterations", text);
    }

    [Fact]
    public async Task When_the_closing_call_fails_too_the_timeout_error_is_reported()
    {
        using var host = new ToolHost();
        var agent = new SubAgent(host.Services, new SubAgentHost { Client = new SlowAfterFirstFinding(hang: true, final: null) }) { Timeout = TimeSpan.FromMilliseconds(150) };
        var text = await agent.RunAsync(new("q"), CancellationToken.None);
        Assert.StartsWith("ERROR [delegate.failed]", text);
        Assert.Contains("timed out", text);
    }

    [Fact]
    public async Task Tool_results_inside_the_sub_agent_are_cut_to_a_smaller_limit_than_the_main_agent_gets()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "big.cs"), string.Join('\n', Enumerable.Range(1, 3000).Select(i => $"// line {i} {new string('y', 30)}")));
        var main = await host.Call("read_file", ("path", "big.cs"));
        Assert.True(main.Length > SubAgentProfile.Research.MaxToolResultChars);

        var client = new FakeChatClient().Call("read_file", new Dictionary<string, object?> { ["path"] = "big.cs" }, "r1").Say("done");
        host.Services.GetRequiredService<SubAgentHost>().Client = client;
        await host.Call("delegate", ("task", "q"));

        var seen = client.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.True(seen.Length < SubAgentProfile.Research.MaxToolResultChars + 200, seen.Length.ToString());
        Assert.Contains("output truncated for the sub-agent", seen);
        Assert.StartsWith("big.cs (3000 lines total", seen);
        Assert.Matches(@"\n\d+\t// line \d+ y{30}\n\[output truncated", seen);   // cut after a complete line
    }

    [Fact]
    public void The_sub_agent_uses_the_tool_set_selected_for_the_workspace()
    {
        using var host = new ToolHost();
        var holder = host.Services.GetRequiredService<SubAgentHost>();
        holder.Tools = new ToolFeatures(false, false, false).Select(host.Tools);
        var client = new FakeChatClient().Say("ok");
        Run(host, client, ("task", "q"));
        var offered = client.Options[0]!.Tools!.Select(t => t.Name).ToList();
        Assert.DoesNotContain("knowledge_search", offered);
        Assert.Contains("read_file", offered);

        holder.Tools = null;   // no selection made (tests, other hosts): every registered read-only tool
        var all = new FakeChatClient().Say("ok");
        Run(host, all, ("task", "q"));
        Assert.Contains("knowledge_search", all.Options[0]!.Tools!.Select(t => t.Name));
    }

    private sealed class HangingClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
