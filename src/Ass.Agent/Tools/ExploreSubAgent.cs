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

/// <summary>Receives sub-agent usage that became known only after the turn it belongs to was closed (see <see cref="SubAgentUsage"/>).</summary>
public delegate void LateSubAgentUsageHandler(long inputTokens, long outputTokens, long cachedInputTokens, int calls);

/// <summary>
/// Token usage of sub-agent model calls that the main agent's response stream never sees. Sub-agents add to it, the runner takes the
/// total when a turn ends and reports it with the turn's own usage, so session totals, cost and the token budget include it.
/// <para>
/// Every sub-agent run is stamped with the turn it started in (<see cref="Begin"/>): <see cref="Take"/> closes that turn, and usage
/// that arrives for a closed turn (a model call that was still in flight when the turn was cancelled or abandoned) is "late". Late usage
/// never shows up in a later turn's figures: it goes straight to <see cref="LateSink"/> (the host adds it to the session totals at once),
/// or waits for <see cref="TakeLate"/> when no sink is attached. <see cref="Discard"/> ends the session: what is pending, and whatever
/// still arrives for runs started before it, is dropped, because the totals it would have been added to are gone.
/// </para>
/// Thread-safe: tools may run concurrently, and a call may complete on another thread while the runner closes the turn. Each usage
/// lands, under one lock, in exactly one place: the open turn, the late channel, or nowhere (discarded session).
/// </summary>
public sealed class SubAgentUsage
{
    private readonly object _lock = new();
    private long _in, _out, _cached;
    private int _calls;
    private long _lateIn, _lateOut, _lateCached;
    private int _lateCalls;
    /// <summary>The open turn; runs stamped with a lower number belong to a turn that was already reported.</summary>
    private long _generation;
    /// <summary>Runs stamped below this belong to a session that was discarded.</summary>
    private long _floor;
    private LateSubAgentUsageHandler? _lateSink;

    /// <summary>
    /// Where late usage is delivered the moment it is known. Called while the accumulator's lock is held, so that after
    /// <see cref="Discard"/> returns no delivery for the old session can still be under way; the handler must therefore be quick, must
    /// not throw and must not call back into sub-agent code. Late usage buffered before a sink was attached is delivered on attaching.
    /// </summary>
    public LateSubAgentUsageHandler? LateSink
    {
        get { lock (_lock) return _lateSink; }
        set
        {
            lock (_lock)
            {
                _lateSink = value;
                if (value is null || _lateCalls == 0) return;
                var (i, o, c, n) = (_lateIn, _lateOut, _lateCached, _lateCalls);
                _lateIn = _lateOut = _lateCached = 0; _lateCalls = 0;
                value(i, o, c, n);
            }
        }
    }

    /// <summary>Starts one sub-agent run in the turn that is open now; everything the run spends is attributed to that turn, whenever it becomes known.</summary>
    public Run Begin()
    {
        lock (_lock) return new Run(this, _generation);
    }

    /// <summary>Adds the usage of one model call to the open turn; a response without usage data is ignored.</summary>
    public void Add(UsageDetails? usage) => Add(usage, null);

    private void Add(UsageDetails? usage, long? generation)
    {
        if (usage is null) return;
        var input = Math.Max(0, usage.InputTokenCount ?? 0);
        var output = Math.Max(0, usage.OutputTokenCount ?? 0);
        var cached = Runtime.TokenUsage.CachedInput(usage);
        lock (_lock)
        {
            var g = generation ?? _generation;
            if (g < _floor) return;   // the session this run belonged to was discarded together with its totals
            if (g == _generation)
            {
                _in += input; _out += output; _cached += cached; _calls++;
            }
            else if (_lateSink is { } sink) sink(input, output, cached, 1);
            else
            {
                _lateIn += input; _lateOut += output; _lateCached += cached; _lateCalls++;
            }
        }
    }

    /// <summary>Closes the open turn: returns what its runs reported so far and starts the next turn from zero. Anything those runs report from now on is late.</summary>
    public (long InputTokens, long OutputTokens, long CachedInputTokens, int Calls) Take()
    {
        lock (_lock)
        {
            var taken = (_in, _out, _cached, _calls);
            _in = _out = _cached = 0; _calls = 0;
            _generation++;
            return taken;
        }
    }

    /// <summary>Late usage that no <see cref="LateSink"/> received; returns it once and starts again from zero.</summary>
    public (long InputTokens, long OutputTokens, long CachedInputTokens, int Calls) TakeLate()
    {
        lock (_lock)
        {
            var taken = (_lateIn, _lateOut, _lateCached, _lateCalls);
            _lateIn = _lateOut = _lateCached = 0; _lateCalls = 0;
            return taken;
        }
    }

    /// <summary>
    /// The session ends (its totals are reset): drops what is pending and makes every run started so far report into the void, so that
    /// tokens of the old session can never be booked on the new one. Call it BEFORE the totals are reset.
    /// </summary>
    public void Discard()
    {
        lock (_lock)
        {
            _in = _out = _cached = 0; _calls = 0;
            _lateIn = _lateOut = _lateCached = 0; _lateCalls = 0;
            _floor = ++_generation;
        }
    }

    /// <summary>One sub-agent run, bound to the turn it started in.</summary>
    public sealed class Run
    {
        private readonly SubAgentUsage _owner;
        private readonly long _generation;
        internal Run(SubAgentUsage owner, long generation) { _owner = owner; _generation = generation; }

        /// <summary>Adds the usage of one model call of this run; a response without usage data is ignored.</summary>
        public void Add(UsageDetails? usage) => _owner.Add(usage, _generation);
    }
}

/// <summary>
/// Read-only sub-agent behind the <c>explore</c> tool: a short-lived, fresh conversation on the same chat client with only the tools in
/// <see cref="ToolNames.ExploreAllowed"/>. Bounded by iterations, output tokens, tool-result size and wall-clock time; never throws except
/// for caller cancellation. When time or iterations run out after something was already found, one last call without tools asks for an
/// answer from those findings, so the work is not thrown away.
/// Token usage of every model call of the sub-agent is added to <see cref="ExploreClientHolder.Usage"/> (the tool boundary only carries text),
/// from where the runner adds it to the turn's usage; the answer footer still tells the main agent what the question cost.
/// The whole run, including the closing call, is booked on the turn that started it: the tool call is awaited by the main agent, so in
/// the normal path all of it is recorded before the runner can close the turn. Only a model call that outlives a cancelled turn reports
/// late, and then it goes to the session totals instead of the next turn (see <see cref="SubAgentUsage"/>).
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
        // Stamped once, before the first model call: a call that completes after the turn was closed must not be booked on a later turn.
        var usage = holder.Usage.Begin();
        var recorder = new RecordingChatClient(client, usage);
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
                return await FinalAnswerAsync(client, recorder, usage, tools, $"reached the limit of {MaxIterations} iterations", ct).ConfigureAwait(false)
                    ?? Fail($"the sub-agent gave no answer within {MaxIterations} iterations.");
            return Answer(text, response.Usage, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await FinalAnswerAsync(client, recorder, usage, tools, $"timed out after {(int)Timeout.TotalSeconds}s", ct).ConfigureAwait(false)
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
    private async Task<string?> FinalAnswerAsync(IChatClient client, RecordingChatClient recorder, SubAgentUsage.Run usage, List<AITool> tools, string reason, CancellationToken ct)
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
            usage.Add(response.Usage);   // this call bypasses the recorder; recorded before the tool returns, so before the turn can end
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
    private sealed class RecordingChatClient(IChatClient inner, SubAgentUsage.Run usage) : DelegatingChatClient(inner)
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
