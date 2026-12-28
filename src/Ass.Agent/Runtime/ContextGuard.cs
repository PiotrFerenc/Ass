using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

/// <summary>Limits of <see cref="ContextGuard"/>.</summary>
public sealed record ContextGuardOptions(int WindowTokens, int MaxOutputTokens)
{
    /// <summary>Fill of the context window (estimated, before the request is sent) at which old tool results are left out. Above the default of the /compact offer.</summary>
    public int TriggerPercent { get; init; } = 80;
    /// <summary>Fill to come down to, well below the trigger: every pass changes the prompt prefix, so passes should be rare.</summary>
    public int TargetPercent { get; init; } = 50;
    /// <summary>The newest results are what the model is working with; they go only when nothing else is left (see <see cref="KeepAtLeast"/>).</summary>
    public int KeepRecentResults { get; init; } = 8;
    public int KeepAtLeast { get; init; } = 2;
    /// <summary>Smaller results are left alone (nothing to gain).</summary>
    public int MinResultChars { get; init; } = 500;
}

/// <summary>
/// Keeps ONE long turn inside the context window. <see cref="HistoryPruner"/> and /compact work between turns, but a turn can make many model
/// calls, each sending everything before it. This client sits directly in front of the endpoint and checks every request: when it would
/// fill the window too far, the oldest tool results are sent as one-line markers. Only the request changes, never the stored history, and a result
/// once left out stays out, so the prefix of the following requests is stable again. The token count is estimated from the characters and
/// calibrated with the usage the endpoint reports.
/// </summary>
public sealed class ContextGuard(IChatClient inner, ContextGuardOptions options) : DelegatingChatClient(inner)
{
    internal const string MarkerPrefix = "[Result left out by the application to stay inside the context window. Call ";
    private const double InitialTokensPerChar = 1 / 3.5;

    private readonly object _lock = new();
    private readonly HashSet<(string CallId, int Length, int Hash)> _left = [];
    private double _tokensPerChar = InitialTokensPerChar;

    /// <summary>Called when a request left out further results: their number and characters.</summary>
    public Action<int, int>? Trimmed { get; set; }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (request, chars) = Prepare(messages, options);
        var response = await base.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
        Calibrate(response.Usage, chars);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (request, chars) = Prepare(messages, options);
        await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents) if (content is UsageContent usage) Calibrate(usage.Details, chars);
            yield return update;
        }
    }

    private void Calibrate(UsageDetails? usage, long chars)
    {
        if (usage?.InputTokenCount is not > 0 || chars < 10_000) return;   // a short request says little about the ratio
        lock (_lock) _tokensPerChar = Math.Clamp((double)usage.InputTokenCount.Value / chars, 0.1, 1.5);
    }

    private sealed record Candidate(int Message, int Content, FunctionResultContent Result, string Text, string? Tool);

    /// <summary>The messages to send and their size in characters, tool definitions included.</summary>
    internal (IReadOnlyList<ChatMessage> Messages, long Chars) Prepare(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = new List<Candidate>();
        long chars = DefinitionChars(chatOptions);
        for (var i = 0; i < list.Count; i++)
        {
            for (var j = 0; j < list[i].Contents.Count; j++)
            {
                var content = list[i].Contents[j];
                switch (content)
                {
                    case TextContent t: chars += t.Text?.Length ?? 0; break;
                    case FunctionCallContent call:
                        names[call.CallId] = call.Name;
                        chars += call.Name.Length + (call.Arguments?.Sum(a => (long)a.Key.Length + (a.Value?.ToString()?.Length ?? 0)) ?? 0);
                        break;
                    case FunctionResultContent result:
                        var text = result.Result?.ToString() ?? "";
                        chars += text.Length;
                        results.Add(new Candidate(i, j, result, text, names.GetValueOrDefault(result.CallId)));
                        break;
                }
            }
        }

        var replace = new List<Candidate>();
        int newResults = 0, newChars = 0;
        lock (_lock)
        {
            if (_left.Count > 0)
                foreach (var r in results)
                    if (_left.Contains(Key(r))) { replace.Add(r); chars -= r.Text.Length - Marker(r).Length; }

            var trigger = Math.Min(options.WindowTokens * (long)options.TriggerPercent / 100, (long)options.WindowTokens - options.MaxOutputTokens);
            if (options.WindowTokens > 0 && chars * _tokensPerChar > trigger)
            {
                var target = Math.Min(options.WindowTokens * (long)options.TargetPercent / 100, trigger);
                var out_ = replace.ToHashSet();
                foreach (var keep in new[] { options.KeepRecentResults, options.KeepAtLeast })
                {
                    foreach (var r in results.SkipLast(keep))
                    {
                        if (chars * _tokensPerChar <= target) break;
                        if (r.Text.Length < options.MinResultChars || !out_.Add(r)) continue;
                        _left.Add(Key(r));
                        replace.Add(r);
                        var gain = r.Text.Length - Marker(r).Length;
                        chars -= gain; newChars += gain; newResults++;
                    }
                    if (chars * _tokensPerChar <= trigger) break;   // the newest results are touched only when the request would still not fit
                }
            }
        }
        if (replace.Count == 0) return (list, chars);
        if (newResults > 0) Trimmed?.Invoke(newResults, newChars);

        var copy = list.ToList();
        foreach (var group in replace.GroupBy(r => r.Message))
        {
            var message = copy[group.Key].Clone();
            message.Contents = message.Contents.ToList();   // Clone shares the content list with the stored history
            foreach (var r in group) message.Contents[r.Content] = new FunctionResultContent(r.Result.CallId, Marker(r));
            copy[group.Key] = message;
        }
        return (copy, chars);
    }

    /// <summary>Call ids alone are not enough: some endpoints number the calls of every response from the start.</summary>
    private static (string, int, int) Key(Candidate r) => (r.Result.CallId, r.Text.Length, string.GetHashCode(r.Text, StringComparison.Ordinal));

    private static string Marker(Candidate r) => $"{MarkerPrefix}{r.Tool ?? "the tool"} again if you need it.]";

    private static long DefinitionChars(ChatOptions? o) =>
        (o?.Instructions?.Length ?? 0) + (o?.Tools?.OfType<AIFunctionDeclaration>().Sum(t => (long)t.Name.Length + t.Description.Length + t.JsonSchema.GetRawText().Length) ?? 0);
}
