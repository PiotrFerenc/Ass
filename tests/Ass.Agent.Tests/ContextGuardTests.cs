using Ass.Agent.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

/// <summary>The check in front of every model call that keeps one long turn inside the context window.</summary>
public class ContextGuardTests
{
    private static List<ChatMessage> Conversation(int results, int size)
    {
        var list = new List<ChatMessage> { new(ChatRole.User, "do it") };
        for (var i = 0; i < results; i++) Add(list, i, size);
        return list;
    }

    private static void Add(List<ChatMessage> list, int i, int size)
    {
        list.Add(new(ChatRole.Assistant, [new FunctionCallContent("c" + i, "read_file", new Dictionary<string, object?> { ["path"] = i + ".cs" })]));
        list.Add(new(ChatRole.Tool, [new FunctionResultContent("c" + i, i + new string('x', size))]));
    }

    private static List<string> Results(IEnumerable<ChatMessage> messages) => messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result!.ToString()!).ToList();
    private static bool Left(string s) => s.StartsWith(ContextGuard.MarkerPrefix, StringComparison.Ordinal);

    [Fact]
    public async Task Small_requests_pass_unchanged()
    {
        var client = new FakeChatClient().Say("ok");
        var messages = Conversation(3, 1000);
        await new ContextGuard(client, new ContextGuardOptions(200_000, 16_000)).GetResponseAsync(messages);
        Assert.Equal(messages, client.Requests[0]);
    }

    [Fact]
    public async Task Oldest_results_are_left_out_of_the_request_but_stay_in_the_history()
    {
        var client = new FakeChatClient().Say("ok");
        var trimmed = (Results: 0, Chars: 0);
        var messages = Conversation(20, 3_500);   // about 20k tokens in a window of 20k
        await new ContextGuard(client, new ContextGuardOptions(20_000, 2_000)) { Trimmed = (r, c) => trimmed = (r, c) }.GetResponseAsync(messages);

        var sent = Results(client.Requests[0]);
        var left = sent.TakeWhile(Left).Count();
        Assert.InRange(left, 8, 12);
        Assert.Contains("read_file again", sent[0]);
        Assert.DoesNotContain(sent.Skip(left), Left);
        Assert.Equal(left, trimmed.Results);
        Assert.True(trimmed.Chars > left * 3_000);
        Assert.DoesNotContain(Results(messages), Left);
        Assert.Equal(messages.Count, client.Requests[0].Count);
    }

    [Fact]
    public async Task What_was_left_out_stays_out_so_the_prefix_of_later_requests_does_not_change()
    {
        var client = new FakeChatClient().Say("1").Say("2").Say("3");
        var passes = 0;
        var guard = new ContextGuard(client, new ContextGuardOptions(20_000, 2_000)) { Trimmed = (_, _) => passes++ };
        var messages = Conversation(20, 3_500);
        await guard.GetResponseAsync(messages);
        for (var i = 20; i < 23; i++) { Add(messages, i, 3_500); if (i > 20) await guard.GetResponseAsync(messages); }

        Assert.Equal(1, passes);
        Assert.Equal(Results(client.Requests[0]), Results(client.Requests[1]).Take(20));
        Assert.Equal(Results(client.Requests[1]), Results(client.Requests[2]).Take(Results(client.Requests[1]).Count));
    }

    [Fact]
    public async Task Recent_results_go_only_when_the_request_would_still_not_fit()
    {
        var client = new FakeChatClient().Say("ok");
        await new ContextGuard(client, new ContextGuardOptions(20_000, 2_000)).GetResponseAsync(Conversation(8, 14_000));   // all "recent", twice the window
        var sent = Results(client.Requests[0]);
        Assert.True(Left(sent[0]));
        Assert.DoesNotContain(sent.TakeLast(2), Left);
    }

    [Fact]
    public async Task Reported_usage_corrects_the_estimate()
    {
        static ChatResponse Dense(IReadOnlyList<ChatMessage> _) => new(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = new UsageDetails { InputTokenCount = 14_000 } };
        var client = new FakeChatClient().Enqueue(Dense).Enqueue(Dense);
        var guard = new ContextGuard(client, new ContextGuardOptions(20_000, 2_000));
        var messages = Conversation(10, 2_800);   // 28k characters: 8k tokens by the first guess, 14k in truth
        await foreach (var _ in guard.GetStreamingResponseAsync(messages)) { }
        Assert.DoesNotContain(Results(client.Requests[0]), Left);
        for (var i = 10; i < 13; i++) Add(messages, i, 2_800);
        await foreach (var _ in guard.GetStreamingResponseAsync(messages)) { }
        Assert.Contains(Results(client.Requests[1]), Left);
    }

    [Fact]
    public async Task One_long_turn_of_the_real_runner_stays_inside_the_window_and_says_so()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        for (var i = 0; i < 30; i++) client.Call("read_file", new Dictionary<string, object?> { ["path"] = i + ".cs" }, "c" + i);
        client.Say("done");
        var settings = new Ass.Application.Models.AssSettings { Provider = "fake", Model = "m", MaxContextWindowTokens = 40_000, MaxOutputTokens = 4_000 };
        var guard = new ContextGuard(client, new ContextGuardOptions(40_000, 4_000));
        var read = AIFunctionFactory.Create((string path) => path + new string('x', 7_000), "read_file", "Reads a file");
        var runner = new AgentRunner(Harness.BuildAgent(guard, dir.Path, [read], settings), "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(), contextGuard: guard);
        var session = await runner.NewSessionAsync(default);

        var events = await Harness.Collect(runner.RunTurnAsync(session, "read them all", default));

        Assert.Contains(events, e => e is HistoryPruned { Results: > 0 });
        Assert.DoesNotContain(events, e => e is TurnError);
        Assert.All(client.Requests, r => Assert.True(Results(r).Sum(t => t.Length) < 40_000 * 3.5));
        Assert.Equal(30, Results(client.Requests[^1]).Count);
        session.Session.TryGetInMemoryChatHistory(out var stored);
        Assert.DoesNotContain(Results(stored!), Left);
    }
}
