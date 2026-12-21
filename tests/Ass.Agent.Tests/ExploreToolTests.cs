using Ass.Agent.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class ExploreToolTests
{
    private static string Run(ToolHost host, FakeChatClient client, params (string, object?)[] args)
    {
        host.Services.GetRequiredService<ExploreClientHolder>().Client = client;
        return host.Call("explore", args).GetAwaiter().GetResult();
    }

    [Fact]
    public void Tool_is_listed_read_only_and_needs_no_approval()
    {
        using var host = new ToolHost();
        Assert.Contains("explore", ToolNames.All);
        Assert.DoesNotContain("explore", ToolNames.AlwaysApproval);
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "explore"));
    }

    [Fact]
    public void Allow_list_excludes_every_write_tool_and_explore_itself()
    {
        foreach (var name in ToolNames.AlwaysApproval) Assert.DoesNotContain(name, ToolNames.ExploreAllowed);
        Assert.DoesNotContain(ToolNames.RunShell, ToolNames.ExploreAllowed);
        Assert.DoesNotContain(ToolNames.Explore, ToolNames.ExploreAllowed);
        Assert.DoesNotContain(ToolNames.BuildProject, ToolNames.ExploreAllowed);
        Assert.DoesNotContain(ToolNames.RunTests, ToolNames.ExploreAllowed);
        using var host = new ToolHost();
        var selected = ExploreSubAgent.SelectTools(host.Tools).Select(t => t.Name).ToList();
        Assert.Contains("read_file", selected);
        Assert.Contains("grep", selected);
        Assert.All(selected, n => Assert.Contains(n, ToolNames.ExploreAllowed));
        Assert.DoesNotContain("write_file", selected);
        Assert.DoesNotContain("run_shell", selected);
    }

    [Fact]
    public void Scripted_sub_agent_uses_only_read_only_tools_and_returns_its_answer()
    {
        using var host = new ToolHost();
        var client = new FakeChatClient().Call("grep", new Dictionary<string, object?> { ["pattern"] = "x" }).Say("Found in src/A.cs:12");
        var text = Run(host, client, ("question", "where is x?"), ("paths", "src/**"));
        Assert.StartsWith("Found in src/A.cs:12", text);
        Assert.Equal(2, client.Requests.Count);
        var offered = client.Options[0]!.Tools!.Select(t => t.Name).ToList();
        Assert.DoesNotContain("write_file", offered);
        Assert.DoesNotContain("run_shell", offered);
        Assert.DoesNotContain("explore", offered);
        Assert.Contains("Start with these paths: src/**", client.Snapshots[0]);
        Assert.Equal(ExploreSubAgent.MaxOutputTokens, client.Options[0]!.MaxOutputTokens);
    }

    [Fact]
    public void Usage_of_every_sub_agent_call_is_reported_to_the_holder()
    {
        using var host = new ToolHost();
        var holder = host.Services.GetRequiredService<ExploreClientHolder>();
        holder.Usage.Take();
        var client = new FakeChatClient()
            .Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("g1", "grep", new Dictionary<string, object?> { ["pattern"] = "x" })]))
                { Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 7, CachedInputTokenCount = 60 } })
            .Say("Found in src/A.cs:12");   // 10 in / 5 out
        Run(host, client, ("question", "where is x?"));
        Assert.Equal((110L, 12L, 60L, 2), holder.Usage.Take());
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.Take());   // taking resets
    }

    [Fact]
    public async Task Usage_spent_before_a_timeout_and_by_the_closing_call_is_still_reported()
    {
        using var host = new ToolHost();
        var holder = new ExploreClientHolder { Client = new SlowAfterFirstFinding(hang: true, firstUsage: new UsageDetails { InputTokenCount = 300, OutputTokenCount = 20 },
            finalUsage: new UsageDetails { InputTokenCount = 400, OutputTokenCount = 30, TotalTokenCount = 430 }) };
        var agent = new ExploreSubAgent(host.Services, holder, "p") { Timeout = TimeSpan.FromMilliseconds(150) };

        var text = await agent.RunAsync("where is x?", null, CancellationToken.None);

        Assert.Contains("[explore used 430 tokens]", text);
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
        var holder = new ExploreClientHolder { Client = new GatedClosingCall(closingStarted, closing) };
        var agent = new ExploreSubAgent(host.Services, holder, "p") { Timeout = TimeSpan.FromMilliseconds(100) };

        var run = agent.RunAsync("where is x?", null, CancellationToken.None);
        await closingStarted.Task;

        // While the closing call is in flight the tool call has not returned: the main agent is still waiting for it, so the runner
        // cannot reach the end of the turn. That is what closes the window in the normal path.
        Assert.False(run.IsCompleted);
        closing.SetResult(ClosingAnswer);
        Assert.Contains("[explore used 430 tokens]", await run);

        Assert.Equal((700L, 50L, 0L, 2), holder.Usage.Take());   // already recorded when the tool result exists
        Assert.Equal((0L, 0L, 0L, 0), holder.Usage.TakeLate());
    }

    [Fact]
    public async Task A_closing_call_that_outlives_its_turn_reports_late_and_not_with_the_next_turn()
    {
        using var host = new ToolHost();
        var closingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new ExploreClientHolder { Client = new GatedClosingCall(closingStarted, closing) };
        var agent = new ExploreSubAgent(host.Services, holder, "p") { Timeout = TimeSpan.FromMilliseconds(100) };

        var run = agent.RunAsync("where is x?", null, CancellationToken.None);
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
        var holder = new ExploreClientHolder { Client = new DeafClient(started, response) };
        var late = new List<(long In, long Out, long Cached, int Calls)>();
        holder.Usage.LateSink = (i, o, c, n) => late.Add((i, o, c, n));
        var agent = new ExploreSubAgent(host.Services, holder, "p");
        using var cts = new CancellationTokenSource();

        var run = agent.RunAsync("where is x?", null, cts.Token);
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
        var text = Run(host, new FakeChatClient().Say(new string('a', 5000)), ("question", "q"));
        Assert.Contains("[answer truncated]", text);
        Assert.True(text.Length < 1700);
    }

    [Fact]
    public void Failures_become_error_text()
    {
        using var host = new ToolHost();
        Assert.StartsWith("ERROR [explore.failed]", Run(host, new FakeChatClient(), ("question", "q"))); // script exhausted -> throws inside
        Assert.StartsWith("ERROR [explore.failed]", Run(host, new FakeChatClient(), ("question", " ")));
    }

    [Fact]
    public async Task Without_client_the_tool_reports_an_error()
    {
        using var host = new ToolHost();
        Assert.StartsWith("ERROR [explore.failed]", await host.Call("explore", ("question", "q")));
    }

    [Fact]
    public async Task Timeout_returns_error_and_caller_cancellation_propagates()
    {
        using var host = new ToolHost();
        var agent = new ExploreSubAgent(host.Services, new ExploreClientHolder { Client = new HangingClient() }, "p") { Timeout = TimeSpan.FromMilliseconds(100) };
        Assert.Contains("timed out", await agent.RunAsync("q", null, CancellationToken.None));
        using var cts = new CancellationTokenSource();
        var agent2 = new ExploreSubAgent(host.Services, new ExploreClientHolder { Client = new HangingClient() }, "p");
        var task = agent2.RunAsync("q", null, cts.Token);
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
        var agent = new ExploreSubAgent(host.Services, new ExploreClientHolder { Client = client }, "p") { Timeout = TimeSpan.FromMilliseconds(150) };

        var text = await agent.RunAsync("where is x?", null, CancellationToken.None);

        Assert.StartsWith("Found so far: src/A.cs:3", text);
        Assert.Contains("timed out after 0s; this answer is based only on what was found until then", text);
        Assert.Contains("[explore used 42 tokens]", text);
        Assert.DoesNotContain("ERROR", text);
        var (messages, options) = client.Requests[^1];
        Assert.IsType<NoneChatToolMode>(options!.ToolMode);                       // no further tool calls possible
        Assert.Equal(ExploreSubAgent.MaxOutputTokens, options.MaxOutputTokens);
        Assert.Contains(messages, m => m.Contents.Any(c => c is FunctionResultContent));   // the grep result found before the timeout
        Assert.Equal(ExploreSubAgent.FinalAnswerRequest, messages[^1].Text);
        Assert.Equal(ChatRole.System, messages[0].Role);
        Assert.False(client.Disposed);                                             // the shared client of the main agent stays usable
    }

    [Fact]
    public async Task Running_out_of_iterations_also_ends_with_an_answer_from_the_findings()
    {
        using var host = new ToolHost();
        var client = new SlowAfterFirstFinding(hang: false);
        var agent = new ExploreSubAgent(host.Services, new ExploreClientHolder { Client = client }, "p");

        var text = await agent.RunAsync("where is x?", null, CancellationToken.None);

        Assert.StartsWith("Found so far: src/A.cs:3", text);
        Assert.Contains($"reached the limit of {ExploreSubAgent.MaxIterations} iterations", text);
    }

    [Fact]
    public async Task When_the_closing_call_fails_too_the_timeout_error_is_reported()
    {
        using var host = new ToolHost();
        var agent = new ExploreSubAgent(host.Services, new ExploreClientHolder { Client = new SlowAfterFirstFinding(hang: true, final: null) }, "p") { Timeout = TimeSpan.FromMilliseconds(150) };
        var text = await agent.RunAsync("q", null, CancellationToken.None);
        Assert.StartsWith("ERROR [explore.failed]", text);
        Assert.Contains("timed out", text);
    }

    [Fact]
    public async Task Tool_results_inside_the_sub_agent_are_cut_to_a_smaller_limit_than_the_main_agent_gets()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "big.cs"), string.Join('\n', Enumerable.Range(1, 3000).Select(i => $"// line {i} {new string('y', 30)}")));
        var main = await host.Call("read_file", ("path", "big.cs"));
        Assert.True(main.Length > ExploreSubAgent.MaxToolResultChars);

        var client = new FakeChatClient().Call("read_file", new Dictionary<string, object?> { ["path"] = "big.cs" }, "r1").Say("done");
        host.Services.GetRequiredService<ExploreClientHolder>().Client = client;
        await host.Call("explore", ("question", "q"));

        var seen = client.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.True(seen.Length < ExploreSubAgent.MaxToolResultChars + 200, seen.Length.ToString());
        Assert.Contains("output truncated for the sub-agent", seen);
        Assert.StartsWith("big.cs (3000 lines total", seen);
        Assert.Matches(@"\n\d+\t// line \d+ y{30}\n\[output truncated", seen);   // cut after a complete line
    }

    [Fact]
    public void The_sub_agent_uses_the_tool_set_selected_for_the_workspace()
    {
        using var host = new ToolHost();
        var holder = host.Services.GetRequiredService<ExploreClientHolder>();
        holder.Tools = new ToolFeatures(false, false, false).Select(host.Tools);
        var client = new FakeChatClient().Say("ok");
        Run(host, client, ("question", "q"));
        var offered = client.Options[0]!.Tools!.Select(t => t.Name).ToList();
        Assert.DoesNotContain("knowledge_search", offered);
        Assert.Contains("read_file", offered);

        holder.Tools = null;   // no selection made (tests, other hosts): every registered read-only tool
        var all = new FakeChatClient().Say("ok");
        Run(host, all, ("question", "q"));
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
