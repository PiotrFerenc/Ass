using Ass.Application.Common;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tools;

/// <summary>
/// Holds the chat client of the current agent runtime so the delegate tool can run its sub-agents on the same model, and the tool set
/// that was selected for this workspace (so a sub-agent never sees tools of features the workspace does not have).
/// </summary>
public sealed class SubAgentHost
{
    public IChatClient? Client { get; set; }
    /// <summary>Tools of the current agent; null means "every registered tool".</summary>
    public IReadOnlyList<AITool>? Tools { get; set; }
    /// <summary>Context window limits for sub-agents with long conversations (edit agents); null: requests are sent as they are.</summary>
    public Runtime.ContextGuardOptions? Guard { get; set; }
    /// <summary>Most output tokens the model may be asked for; null: no limit known.</summary>
    public int? MaxOutputTokens { get; set; }
    /// <summary>Tokens spent by sub-agents; the runner takes them at the end of each turn (the tool boundary itself only carries text).</summary>
    public SubAgentUsage Usage { get; } = new();
    /// <summary>What sub-agents are doing right now; the runner turns it into events of the turn.</summary>
    public SubAgentProgress Progress { get; } = new();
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
    private int _runs;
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
        lock (_lock) return new Run(this, _generation, ++_runs);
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
            _in = _out = _cached = 0; _calls = 0; _runs = 0;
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
            _in = _out = _cached = 0; _calls = 0; _runs = 0;
            _lateIn = _lateOut = _lateCached = 0; _lateCalls = 0;
            _floor = ++_generation;
        }
    }

    /// <summary>One sub-agent run, bound to the turn it started in.</summary>
    public sealed class Run
    {
        private readonly SubAgentUsage _owner;
        private readonly long _generation;
        internal Run(SubAgentUsage owner, long generation, int number) { _owner = owner; _generation = generation; Number = number; }

        /// <summary>1 for the first run started in its turn, 2 for the second, ...</summary>
        public int Number { get; }

        /// <summary>Adds the usage of one model call of this run; a response without usage data is ignored.</summary>
        public void Add(UsageDetails? usage) => _owner.Add(usage, _generation);
    }
}

/// <summary>
/// Tells the runner of the current turn what sub-agents are doing (UI progress). At most one subscriber: turns do not overlap. The run
/// reports only while it is not cancelled, so a call that outlives its turn cannot show up in the next one.
/// </summary>
public sealed class SubAgentProgress
{
    private Action<Runtime.SubAgentActivity>? _sink;

    /// <summary>Delivers reports to <paramref name="sink"/> until the result is disposed.</summary>
    public IDisposable Subscribe(Action<Runtime.SubAgentActivity> sink)
    {
        Volatile.Write(ref _sink, sink);
        return new Subscription(this, sink);
    }

    internal void Report(Runtime.SubAgentActivity activity) => Volatile.Read(ref _sink)?.Invoke(activity);

    private sealed class Subscription(SubAgentProgress owner, Action<Runtime.SubAgentActivity> sink) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._sink, null, sink);
    }
}

/// <summary>What the main agent hands over; the sub-agent knows nothing else.</summary>
internal sealed record SubAgentTask(string Task, string? Context = null, string? Profile = null, string? ExpectedOutput = null,
    string? Instructions = null, IReadOnlyList<string>? Tools = null, string? Effort = null, string? ContinueChange = null)
{
    internal string ToPrompt()
    {
        var text = Task.Trim();
        if (Context is not null) text += $"\n\nContext from the calling agent:\n{Context.Trim()}";
        if (ExpectedOutput is not null) text += $"\n\nExpected output:\n{ExpectedOutput.Trim()}";
        return text;
    }
}

/// <summary>
/// The sub-agent behind the <c>delegate</c> tool: created for one task as a fresh conversation on the main agent's chat client, with the
/// instructions, tools and limits of a <see cref="SubAgentProfile"/>, and gone when it has answered. Bounded by iterations, output tokens,
/// tool-result size, wall-clock time and the number of delegations per turn; never throws except for caller cancellation. When time or
/// iterations run out after something was already found, one last call without tools asks for an answer from those findings, so the work
/// is not thrown away.
/// Token usage of every model call of the sub-agent is added to <see cref="SubAgentHost.Usage"/> (the tool boundary only carries text),
/// from where the runner adds it to the turn's usage; the answer footer still tells the main agent what the task cost.
/// The whole run, including the closing call, is booked on the turn that started it: the tool call is awaited by the main agent, so in
/// the normal path all of it is recorded before the runner can close the turn. Only a model call that outlives a cancelled turn reports
/// late, and then it goes to the session totals instead of the next turn (see <see cref="SubAgentUsage"/>).
/// </summary>
internal sealed class SubAgent(IServiceProvider services, SubAgentHost host)
{
    /// <summary>Delegations per turn: far more than sensible use needs, but a model that delegates in circles is stopped.</summary>
    internal const int MaxRunsPerTurn = 8;
    /// <summary>Sub-agents of one <see cref="RunManyAsync"/> call that work at the same time: each sends its own model requests, and endpoints limit those.</summary>
    internal const int MaxParallelRuns = 4;
    private const int MaxTaskTitleChars = 100;
    internal static readonly TimeSpan DefaultFinalAnswerTimeout = TimeSpan.FromSeconds(20);

    internal const string FinalAnswerRequest =
        "[Note from the application: you are out of time. Do not call any more tools. Answer now from what you have found so far, " +
        "with path:line references, and say briefly what you could not check.]";

    /// <summary>Replaces the profile's timeout (tests).</summary>
    public TimeSpan? Timeout { get; init; }
    /// <summary>Extra time for the single closing call without tools after the timeout or the iteration limit was hit.</summary>
    public TimeSpan FinalAnswerTimeout { get; init; } = DefaultFinalAnswerTimeout;

    /// <summary>Structural filter: allow-listed plain functions only; anything approval-gated is dropped, whatever the list says.</summary>
    internal static IReadOnlyList<AITool> SelectTools(IEnumerable<AITool> all, IReadOnlySet<string> allowed) =>
        all.Where(t => t is AIFunction && t is not ApprovalRequiredAIFunction && allowed.Contains(t.Name)).ToList();

    /// <summary>
    /// Runs independent tasks side by side, at most <see cref="MaxParallelRuns"/> at a time; the answers keep the order of the tasks. A task
    /// that fails gives its error text in its place, and its time limit starts when it starts, not while it waits. Safe because sub-agents
    /// only read: the services behind their tools serialise access to what they share. Caller cancellation stops all of them.
    /// </summary>
    public async Task<string> RunManyAsync(IReadOnlyList<SubAgentTask> tasks, CancellationToken ct)
    {
        if (tasks.Count == 0) return Fail("tasks must not be empty.");
        if (tasks.Count > MaxRunsPerTurn) return Fail($"{tasks.Count} tasks given; at most {MaxRunsPerTurn} are allowed per turn.");
        var shared = host.Client is { } client ? new SharedRequestLimit().Wrap(client) : null;
        var answers = await Bounded.MapAsync(tasks, MaxParallelRuns, t => RunAsync(t, shared, ct), ct).ConfigureAwait(false);
        // An error alone must look like one: the runner, the renderer and the evals recognise a failed call by its first characters.
        var failed = answers.All(a => a.StartsWith(FailPrefix, StringComparison.Ordinal)) ? Fail("no task was completed.") + "\n" : "";
        return failed + string.Join("\n\n", answers.Select((a, i) => $"=== {i + 1}. {Title(tasks[i].Task)} ===\n{a}"));
    }

    /// <summary>The start of the task on one line, so that the main agent can match the answer to it.</summary>
    internal static string Title(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length == 0 ? "(no task)" : line.Length <= MaxTaskTitleChars ? line : line[..(MaxTaskTitleChars - 1)] + "…";
    }

    public Task<string> RunAsync(SubAgentTask task, CancellationToken ct) => RunAsync(task, host.Client, ct);

    private async Task<string> RunAsync(SubAgentTask task, IChatClient? client, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.Task)) return Fail("task must not be empty.");
        var all = host.Tools ?? services.GetServices<AITool>().ToList();
        var shaped = SubAgentProfile.For(task, SelectTools(all, SubAgentProfile.Permitted).Select(t => t.Name));
        if (shaped.IsFailure) return ToolOutput.Error(shaped.Error!);
        var profile = shaped.Value;
        if (client is null) return Fail("no chat client available.");
        // Stamped once, before the first model call: a call that completes after the turn was closed must not be booked on a later turn.
        var usage = host.Usage.Begin();
        if (usage.Number > MaxRunsPerTurn)
            return LimitReached;
        // The call this run belongs to; read here, because inside the sub-agent the current context is that of its own tool calls.
        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
        var tools = SelectTools(all, profile.AllowedTools)
            .Select(t => (AITool)new SubAgentFunction((AIFunction)t, profile.MaxToolResultChars, host.Progress, callId)).ToList();
        return await ConverseAsync(client, profile, task.ToPrompt(), tools, usage, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The conversation itself: a fresh one on <paramref name="client"/>, with exactly the given tools and the limits of the profile.
    /// Returns the answer or an error text; throws only for caller cancellation.
    /// </summary>
    internal async Task<string> ConverseAsync(IChatClient client, SubAgentProfile profile, string prompt, List<AITool> tools, SubAgentUsage.Run usage, CancellationToken ct)
    {
        var recorder = new RecordingChatClient(client, usage);
        var limit = Timeout ?? profile.Timeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try
        {
            // Not disposed: the builder would dispose the shared chat client of the main agent with it.
            var sub = new ChatClientBuilder(recorder)
                .UseFunctionInvocation(configure: f => { f.MaximumIterationsPerRequest = profile.MaxIterations; f.AllowConcurrentInvocation = false; })
                .Build();
            var response = await sub.GetResponseAsync(
                [new ChatMessage(ChatRole.System, profile.Instructions), new ChatMessage(ChatRole.User, prompt)],
                new ChatOptions { Tools = [..tools], MaxOutputTokens = profile.MaxOutputTokens }, timeout.Token).ConfigureAwait(false);
            var text = response.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                return await FinalAnswerAsync(client, recorder, usage, profile, tools, $"reached the limit of {profile.MaxIterations} iterations", ct).ConfigureAwait(false)
                    ?? Fail($"the sub-agent gave no answer within {profile.MaxIterations} iterations.");
            return Answer(text, profile, response.Usage, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await FinalAnswerAsync(client, recorder, usage, profile, tools, $"timed out after {(int)limit.TotalSeconds}s", ct).ConfigureAwait(false)
                ?? Fail($"timed out after {(int)limit.TotalSeconds}s.");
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
    private async Task<string?> FinalAnswerAsync(IChatClient client, RecordingChatClient recorder, SubAgentUsage.Run usage, SubAgentProfile profile, List<AITool> tools, string reason, CancellationToken ct)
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
                new ChatOptions { Tools = [..tools], ToolMode = ChatToolMode.None, MaxOutputTokens = profile.MaxOutputTokens }, timeout.Token).ConfigureAwait(false);
            usage.Add(response.Usage);   // this call bypasses the recorder; recorded before the tool returns, so before the turn can end
            var text = response.Text?.Trim();
            return string.IsNullOrEmpty(text) ? null : Answer(text, profile, response.Usage, $"[delegate {reason}; this answer is based only on what was found until then]");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private static string Answer(string text, SubAgentProfile profile, UsageDetails? usage, string? note)
    {
        if (text.Length > profile.MaxAnswerChars) text = text[..profile.MaxAnswerChars] + "\n[answer truncated]";
        if (note is not null) text += "\n" + note;
        return usage?.TotalTokenCount is > 0 ? $"{text}\n[delegate used {usage.TotalTokenCount} tokens]" : text;
    }

    private const string FailCode = "delegate.failed";
    internal const string FailPrefix = $"ERROR [{FailCode}]";
    internal static readonly string LimitReached = Fail($"the limit of {MaxRunsPerTurn} delegations per turn is reached; continue with your own tools.");
    internal static string Fail(string message) => ToolOutput.Error(new Error(FailCode, message));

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
}

/// <summary>A tool as the sub-agent sees it: reports the call as progress and caps the text result (cut on a line boundary, with a note on how to get the rest).</summary>
internal sealed class SubAgentFunction(AIFunction inner, int max, SubAgentProgress progress, string? callId, Action? completed = null) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (callId is not null && !cancellationToken.IsCancellationRequested)
            progress.Report(new Runtime.SubAgentActivity(callId, Name, new Dictionary<string, object?>(arguments)));
        object? result;
        try { result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false); }
        finally { completed?.Invoke(); }
        var text = result as string ?? (result is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e ? e.GetString() : null);
        if (text is null || text.Length <= max) return result;
        var cut = text.LastIndexOf('\n', max);
        if (cut < max / 2) cut = max;
        return text[..cut] + $"\n[output truncated for the sub-agent: {text.Length - cut} more characters omitted; narrow the search or read a smaller range (offset_line/max_lines)]";
    }
}
