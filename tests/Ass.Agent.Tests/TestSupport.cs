using System.Runtime.CompilerServices;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Agent.Tests;

/// <summary>Scripted chat client: each call pops the next response factory.</summary>
internal sealed class FakeChatClient : IChatClient
{
    private readonly Queue<Func<IReadOnlyList<ChatMessage>, ChatResponse>> _script = new();
    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];
    public List<ChatOptions?> Options { get; } = [];
    public List<string> Snapshots { get; } = [];

    public FakeChatClient Say(string text) => Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, text) { MessageId = Guid.NewGuid().ToString("N") }) { ResponseId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop, CreatedAt = DateTimeOffset.UtcNow, Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 } });
    public FakeChatClient Call(string name, IDictionary<string, object?>? args = null, string? callId = null) =>
        Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId ?? Guid.NewGuid().ToString("N"), name, args)])));
    public FakeChatClient Enqueue(Func<IReadOnlyList<ChatMessage>, ChatResponse> f) { _script.Enqueue(f); return this; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
    {
        var list = messages.ToList();
        Requests.Add(list);
        Snapshots.Add(string.Join(" | ", list.Select(m => m.Role + ":" + m.Text.Replace("\n", " "))));
        Options.Add(options);
        if (!_script.TryDequeue(out var f)) throw new InvalidOperationException("Script exhausted");
        return Task.FromResult(f(list));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
        Stream(messages.ToList(), options, ct);

    private async IAsyncEnumerable<ChatResponseUpdate> Stream(List<ChatMessage> messages, ChatOptions? options, [EnumeratorCancellation] CancellationToken ct)
    {
        var r = await GetResponseAsync(messages, options, ct);
        foreach (var u in r.ToChatResponseUpdates()) yield return u;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

internal sealed class MemorySessionStore : ISessionStore
{
    public Dictionary<string, (SessionMeta Meta, string Json)> Items { get; } = [];
    public Task SaveAsync(SessionMeta meta, string s, CancellationToken ct) { Items[meta.Id] = (meta, s); return Task.CompletedTask; }
    public Task<(SessionMeta Meta, string Serialized)?> LoadAsync(string id, CancellationToken ct) =>
        Task.FromResult<(SessionMeta, string)?>(Items.TryGetValue(id, out var v) ? v : null);
    public Task<IReadOnlyList<SessionMeta>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionMeta>>(Items.Values.Select(v => v.Meta).ToList());
}

internal sealed class ScriptedApprovals(params ApprovalDecision[] decisions) : IApprovalHandler
{
    private int _i;
    public List<ToolApprovalRequest> Seen { get; } = [];
    public ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest r, CancellationToken ct)
    {
        Seen.Add(r);
        return new(decisions[Math.Min(_i++, decisions.Length - 1)]);
    }
}

/// <summary>Rejects every call with the comment <paramref name="comment"/> gives for it.</summary>
internal sealed class CommentingApprovals(Func<ToolApprovalRequest, string?> comment) : IApprovalHandler
{
    public ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest r, CancellationToken ct) => new(ApprovalDecision.Reject);
    public ValueTask<ApprovalAnswer> AnswerAsync(ToolApprovalRequest r, CancellationToken ct) => new(new ApprovalAnswer(ApprovalDecision.Reject, comment(r)));
}

internal sealed class RecordingHooks : IAgentTurnHooks
{
    public int Begin, End;
    public ValueTask BeginTurnAsync(CancellationToken ct) { Begin++; return ValueTask.CompletedTask; }
    public ValueTask EndTurnAsync(CancellationToken ct) { End++; return ValueTask.CompletedTask; }
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ass-agent-tests-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

internal static class Harness
{
    public sealed class Counter { public int Writes; public List<string> Written = []; }

    public static AITool WriteTool(Counter c) =>
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create((string path) => { c.Writes++; c.Written.Add(path); return "written " + path; }, "write_file", "Writes a file"));

    public static AITool ReadTool() => AIFunctionFactory.Create((string path) => "content of " + path, "read_file", "Reads a file");

    public static AIAgent BuildAgent(IChatClient client, string root, IEnumerable<AITool> tools, Ass.Application.Models.AssSettings? settings = null)
    {
        var opts = Ass.Agent.Runtime.HarnessAgentFactory.BuildOptions(settings ?? new AssSettings { Provider = "fake", Model = "m" }, root, null, tools.ToList(), null);
        return client.AsHarnessAgent(opts, NullLoggerFactory.Instance, Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection()));
    }

    public static async Task<List<AgentEvent>> Collect(IAsyncEnumerable<AgentEvent> s)
    {
        var l = new List<AgentEvent>();
        await foreach (var e in s) l.Add(e);
        return l;
    }
}

internal sealed class CapturingLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory
{
    public List<string> Lines { get; } = [];
    public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider p) { }
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string c) => new L(this, c);
    public void Dispose() { }
    private sealed class L(CapturingLoggerFactory f, string c) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel l) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel l, Microsoft.Extensions.Logging.EventId e, TState s, Exception? ex, Func<TState, Exception?, string> fmt) => f.Lines.Add(c.Split('.').Last() + ": " + fmt(s, ex));
    }
}
