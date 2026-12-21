using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tools;

/// <summary>
/// Holds the chat client of the current agent runtime so the explore tool can run its sub-agent on the same model, and the tool set
/// that was selected for this workspace (so the sub-agent never sees tools of features the workspace does not have).
/// </summary>
public sealed class ExploreClientHolder
{
    public IChatClient? Client { get; set; }
    /// <summary>Tools of the current agent; null means "every registered tool".</summary>
    public IReadOnlyList<AITool>? Tools { get; set; }
    /// <summary>Tokens spent by the sub-agent; the runner takes them at the end of each turn (the tool boundary itself only carries text).</summary>
    public SubAgentUsage Usage { get; } = new();
}

/// <summary>
/// Token usage of sub-agent model calls that the main agent's response stream never sees. Sub-agents add to it, the runner takes the
/// total when a turn ends and reports it with the turn's own usage, so session totals, cost and the token budget include it.
/// Thread-safe: tools may run concurrently. Usage added after a turn was closed (a cancelled call finishing late) is reported with the next turn.
/// </summary>
public sealed class SubAgentUsage
{
    private readonly object _lock = new();
    private long _in, _out, _cached;
    private int _calls;

    /// <summary>Adds the usage of one model call; a response without usage data is ignored.</summary>
    public void Add(UsageDetails? usage)
    {
        if (usage is null) return;
        lock (_lock)
        {
            _in += Math.Max(0, usage.InputTokenCount ?? 0);
            _out += Math.Max(0, usage.OutputTokenCount ?? 0);
            _cached += Runtime.TokenUsage.CachedInput(usage);
            _calls++;
        }
    }

    /// <summary>Returns what was added since the last call and starts again from zero.</summary>
    public (long InputTokens, long OutputTokens, long CachedInputTokens, int Calls) Take()
    {
        lock (_lock)
        {
            var taken = (_in, _out, _cached, _calls);
            _in = _out = _cached = 0; _calls = 0;
            return taken;
        }
    }
}

/// <summary>
/// Read-only sub-agent behind the <c>explore</c> tool: a short-lived, fresh conversation on the same chat client with only the tools in
/// <see cref="ToolNames.ExploreAllowed"/>. Bounded by iterations, output tokens, tool-result size and wall-clock time; never throws except
/// for caller cancellation. When time or iterations run out after something was already found, one last call without tools asks for an
/// answer from those findings, so the work is not thrown away.
/// Token usage of every model call of the sub-agent is added to <see cref="ExploreClientHolder.Usage"/> (the tool boundary only carries text),
/// from where the runner adds it to the turn's usage; the answer footer still tells the main agent what the question cost.
/// </summary>
internal sealed class ExploreSubAgent(IServiceProvider services, ExploreClientHolder holder, string instructions)
{
    internal const int MaxIterations = 12, MaxOutputTokens = 1500, MaxAnswerChars = 1500;
    /// <summary>Tool results inside the sub-agent are cut to this size (the main agent's limit is <see cref="ToolOutput.MaxChars"/>).</summary>
    internal const int MaxToolResultChars = 6_000;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DefaultFinalAnswerTimeout = TimeSpan.FromSeconds(20);

    internal const string FinalAnswerRequest =
        "[Note from the application: you are out of time. Do not call any more tools. Answer the question now from what you have found so far, " +
        "with path:line references, and say briefly what you could not check.]";

    public TimeSpan Timeout { get; init; } = DefaultTimeout;
    /// <summary>Extra time for the single closing call without tools after <see cref="Timeout"/> or the iteration limit was hit.</summary>
    public TimeSpan FinalAnswerTimeout { get; init; } = DefaultFinalAnswerTimeout;

    /// <summary>Structural filter: allow-listed plain read-only functions only; anything approval-gated is dropped.</summary>
    internal static IReadOnlyList<AITool> SelectTools(IEnumerable<AITool> all) =>
        all.Where(t => t is AIFunction && t is not ApprovalRequiredAIFunction && ToolNames.ExploreAllowed.Contains(t.Name)).ToList();

    public async Task<string> RunAsync(string question, string? paths, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question)) return Fail("question must not be empty.");
        var client = holder.Client;
        if (client is null) return Fail("no chat client available.");
        var tools = SelectTools(holder.Tools ?? services.GetServices<AITool>()).Select(t => (AITool)new BoundedResultFunction((AIFunction)t, MaxToolResultChars)).ToList();
        var recorder = new RecordingChatClient(client, holder.Usage);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            // Not disposed: the builder would dispose the shared chat client of the main agent with it.
            var sub = new ChatClientBuilder(recorder)
                .UseFunctionInvocation(configure: f => { f.MaximumIterationsPerRequest = MaxIterations; f.AllowConcurrentInvocation = false; })
                .Build();
            var user = string.IsNullOrWhiteSpace(paths) ? question : $"{question}\n\nStart with these paths: {paths}";
            var response = await sub.GetResponseAsync(
                [new ChatMessage(ChatRole.System, instructions), new ChatMessage(ChatRole.User, user)],
                new ChatOptions { Tools = [..tools], MaxOutputTokens = MaxOutputTokens }, timeout.Token).ConfigureAwait(false);
            var text = response.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                return await FinalAnswerAsync(client, recorder, tools, $"reached the limit of {MaxIterations} iterations", ct).ConfigureAwait(false)
                    ?? Fail($"the sub-agent gave no answer within {MaxIterations} iterations.");
            return Answer(text, response.Usage, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await FinalAnswerAsync(client, recorder, tools, $"timed out after {(int)Timeout.TotalSeconds}s", ct).ConfigureAwait(false)
                ?? Fail($"timed out after {(int)Timeout.TotalSeconds}s.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    /// <summary>
    /// One closing model call on the conversation recorded so far, with tool calls switched off. Null when nothing was found yet
    /// (no tool result in the conversation) or the call fails too; the caller then reports the plain error.
    /// </summary>
    private async Task<string?> FinalAnswerAsync(IChatClient client, RecordingChatClient recorder, List<AITool> tools, string reason, CancellationToken ct)
    {
        var history = recorder.LastRequest;
        if (history is null || !history.Any(m => m.Contents.Any(c => c is FunctionResultContent))) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FinalAnswerTimeout);
        try
        {
            var response = await client.GetResponseAsync(
                [..history, new ChatMessage(ChatRole.User, FinalAnswerRequest)],
                // The tools stay declared (the history contains their calls) but the model may not call them.
                new ChatOptions { Tools = [..tools], ToolMode = ChatToolMode.None, MaxOutputTokens = MaxOutputTokens }, timeout.Token).ConfigureAwait(false);
            holder.Usage.Add(response.Usage);   // this call bypasses the recorder
            var text = response.Text?.Trim();
            return string.IsNullOrEmpty(text) ? null : Answer(text, response.Usage, $"[explore {reason}; this answer is based only on what was found until then]");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private static string Answer(string text, UsageDetails? usage, string? note)
    {
        if (text.Length > MaxAnswerChars) text = text[..MaxAnswerChars] + "\n[answer truncated]";
        if (note is not null) text += "\n" + note;
        return usage?.TotalTokenCount is > 0 ? $"{text}\n[explore used {usage.TotalTokenCount} tokens]" : text;
    }

    private static string Fail(string message) => ToolOutput.Error(new Error("explore.failed", message));

    /// <summary>
    /// Remembers the messages of the latest request: after a timeout they are the findings so far (a consistent prefix of the conversation).
    /// Also reports the usage of every completed call, so tokens spent before a timeout or an error are not lost with the response.
    /// </summary>
    private sealed class RecordingChatClient(IChatClient inner, SubAgentUsage usage) : DelegatingChatClient(inner)
    {
        public IReadOnlyList<ChatMessage>? LastRequest { get; private set; }

        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            LastRequest = list;
            var response = await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
            usage.Add(response.Usage);
            return response;
        }

        protected override void Dispose(bool disposing) { /* the inner client belongs to the main agent */ }
    }

    /// <summary>Caps the text result of a tool for the sub-agent (cut on a line boundary, with a note on how to get the rest).</summary>
    private sealed class BoundedResultFunction(AIFunction inner, int max) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
            var text = result as string ?? (result is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e ? e.GetString() : null);
            if (text is null || text.Length <= max) return result;
            var cut = text.LastIndexOf('\n', max);
            if (cut < max / 2) cut = max;
            return text[..cut] + $"\n[output truncated for the sub-agent: {text.Length - cut} more characters omitted; narrow the search or read a smaller range (offset_line/max_lines)]";
        }
    }
}
