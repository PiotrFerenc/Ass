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
