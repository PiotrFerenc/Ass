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
