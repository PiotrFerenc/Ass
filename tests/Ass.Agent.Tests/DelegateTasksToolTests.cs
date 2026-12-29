using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class DelegateTasksToolTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Answers from the task text on a worker thread and records how many requests were in flight. Safe for concurrent calls.</summary>
    private sealed class TaskClient(Func<string, CancellationToken, Task<string>> answer) : IChatClient
    {
        private readonly object _lock = new();
        private int _running;
        public int Peak { get; private set; }
        public int Requests { get; private set; }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            lock (_lock) { Requests++; Peak = Math.Max(Peak, ++_running); }
            try
            {
                await Task.Yield();
                var text = await answer(list.First(m => m.Role == ChatRole.User).Text, ct);
                if (text == "grep" && !list.Any(m => m.Contents.Any(c => c is FunctionResultContent)))
                    return new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("g", "grep", new Dictionary<string, object?> { ["pattern"] = "x" })]));
                return new(new ChatMessage(ChatRole.Assistant, text)) { Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 } };
            }
            finally { lock (_lock) _running--; }
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static IReadOnlyList<SubAgentTask> Tasks(int count) => Enumerable.Range(1, count).Select(i => new SubAgentTask($"q{i}")).ToList();

    [Fact]
    public async Task Tasks_run_at_the_same_time_and_the_answers_keep_their_order()
    {
        using var host = new ToolHost();
        // Each answer waits for a later task: this can only finish when all three are in flight together.
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new SubAgentHost
        {
            Client = new TaskClient(async (task, ct) =>
            {
                if (task == "q1") await second.Task.WaitAsync(ct);
                if (task == "q2") { await third.Task.WaitAsync(ct); second.SetResult(); }
                if (task == "q3") third.SetResult();
                return "answer to " + task;
            }),
        };

        var text = await new SubAgent(host.Services, holder).RunManyAsync(Tasks(3), default).WaitAsync(Patience);

        Assert.Equal("=== 1. q1 ===\nanswer to q1\n[delegate used 15 tokens]\n\n=== 2. q2 ===\nanswer to q2\n[delegate used 15 tokens]\n\n=== 3. q3 ===\nanswer to q3\n[delegate used 15 tokens]", text);
        Assert.Equal((30L, 15L, 0L, 3), holder.Usage.Take());
    }

    [Fact]
    public async Task Only_a_few_tasks_run_at_once_and_both_tools_share_the_limit_per_turn()
    {
        using var host = new ToolHost();
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var client = new TaskClient(async (_, ct) =>
        {
            if (Interlocked.Increment(ref started) == SubAgent.MaxParallelRuns) full.SetResult();
            await full.Task.WaitAsync(ct);
            await Task.Delay(20, ct);   // room for a task too many to show up in the peak
            return "ok";
        });
        var agent = new SubAgent(host.Services, new SubAgentHost { Client = client });

        var text = await agent.RunManyAsync(Tasks(SubAgent.MaxRunsPerTurn), default).WaitAsync(Patience);

        Assert.DoesNotContain("ERROR", text);
        Assert.Equal((SubAgent.MaxParallelRuns, SubAgent.MaxRunsPerTurn), (client.Peak, client.Requests));
        Assert.Contains($"limit of {SubAgent.MaxRunsPerTurn} delegations", await agent.RunAsync(new("one more"), default));
        Assert.StartsWith("ERROR [delegate.failed]: no task was completed.", await agent.RunManyAsync(Tasks(2), default));
        Assert.Equal(SubAgent.MaxRunsPerTurn, client.Requests);
    }

    [Fact]
    public async Task A_failed_task_leaves_the_others_alone_and_only_a_total_failure_looks_like_an_error()
    {
        using var host = new ToolHost();
        var holder = new SubAgentHost { Client = new TaskClient((task, _) => task == "q2" ? throw new InvalidOperationException("boom") : Task.FromResult("ok")) };
        var agent = new SubAgent(host.Services, holder);

        var some = await agent.RunManyAsync([new("q1"), new("q2"), new("q3", Profile: "edit")], default);
        Assert.StartsWith("=== 1. q1 ===\nok", some);
        Assert.Contains("=== 2. q2 ===\nERROR [delegate.failed]: boom", some);
        Assert.Contains("=== 3. q3 ===\nERROR [delegate.failed]: unknown profile 'edit'", some);

        Assert.StartsWith("ERROR [delegate.failed]: no task was completed.\n=== 1. q2 ===", await agent.RunManyAsync([new("q2")], default));
    }

    [Fact]
    public async Task Cancelling_the_turn_stops_every_task()
    {
        using var host = new ToolHost();
        var started = new CountdownEvent(SubAgent.MaxParallelRuns);
        var client = new TaskClient(async (_, ct) => { started.Signal(); await Task.Delay(Timeout.Infinite, ct); return ""; });
        using var cts = new CancellationTokenSource();

        var run = new SubAgent(host.Services, new SubAgentHost { Client = client }).RunManyAsync(Tasks(6), cts.Token);
        Assert.True(started.Wait(Patience));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Patience));
        Assert.Equal(SubAgent.MaxParallelRuns, client.Requests);   // the waiting ones never started
    }

    [Fact]
    public async Task In_a_plan_mode_turn_one_call_runs_all_tasks_without_approval_and_reports_their_steps_and_tokens()
    {
        using var host = new ToolHost();
        var subAgents = host.Services.GetRequiredService<SubAgentHost>();
        subAgents.Client = new TaskClient((_, _) => Task.FromResult("grep"));
        using var tasks = JsonDocument.Parse("""[{"task":"a","context":"c","expected_output":"e"},{"task":"b","profile":"review"}]""");
        var main = new FakeChatClient().Call("delegate_tasks", new Dictionary<string, object?> { ["tasks"] = tasks.RootElement }, "d1").Say("done");
        var runner = new AgentRunner(Harness.BuildAgent(main, host.Dir.Path, [host.Tools.Single(t => t.Name == "delegate_tasks")]), "fake", "m", "cfg", new MemorySessionStore(),
            new ScriptedApprovals(), new RecordingHooks(), subAgentUsage: subAgents.Usage, subAgentProgress: subAgents.Progress);

        var events = new List<AgentEvent>();
        await foreach (var e in runner.RunTurnAsync(await runner.NewSessionAsync(default), "go", default)) events.Add(e);

        Assert.DoesNotContain(events, e => e is ApprovalRequested or TurnError);
        Assert.Equal(["d1", "d1"], events.OfType<SubAgentActivity>().Select(a => a.ParentCallId));
        var result = events.OfType<ToolCallCompleted>().Single().Result!;
        Assert.StartsWith("=== 1. a ===\ngrep", result);
        Assert.Contains("=== 2. b ===\ngrep", result);
        Assert.Equal(30, events.OfType<TurnCompleted>().Single().SubAgentTokens);
    }
}
