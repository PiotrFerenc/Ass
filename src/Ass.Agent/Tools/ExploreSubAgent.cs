using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tools;

/// <summary>Holds the chat client of the current agent runtime so the explore tool can run its sub-agent on the same model.</summary>
public sealed class ExploreClientHolder
{
    public IChatClient? Client { get; set; }
}

/// <summary>
/// Read-only sub-agent behind the <c>explore</c> tool: a short-lived, fresh conversation on the same chat client with only the tools in
/// <see cref="ToolNames.ExploreAllowed"/>. Bounded by iterations, output tokens and wall-clock time; never throws except for caller cancellation.
/// Token usage of the sub-agent is NOT added to the turn's usage counters (the tool boundary only carries text); it is reported in the answer footer.
/// </summary>
internal sealed class ExploreSubAgent(IServiceProvider services, ExploreClientHolder holder, string instructions)
{
    internal const int MaxIterations = 12, MaxOutputTokens = 1500, MaxAnswerChars = 1500;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>Structural filter: allow-listed plain read-only functions only; anything approval-gated is dropped.</summary>
    internal static IReadOnlyList<AITool> SelectTools(IEnumerable<AITool> all) =>
        all.Where(t => t is AIFunction && t is not ApprovalRequiredAIFunction && ToolNames.ExploreAllowed.Contains(t.Name)).ToList();

    public async Task<string> RunAsync(string question, string? paths, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question)) return Fail("question must not be empty.");
        var client = holder.Client;
        if (client is null) return Fail("no chat client available.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var tools = SelectTools(services.GetServices<AITool>());
            using var sub = new ChatClientBuilder(client)
                .UseFunctionInvocation(configure: f => { f.MaximumIterationsPerRequest = MaxIterations; f.AllowConcurrentInvocation = false; })
                .Build();
            var user = string.IsNullOrWhiteSpace(paths) ? question : $"{question}\n\nStart with these paths: {paths}";
            var response = await sub.GetResponseAsync(
                [new ChatMessage(ChatRole.System, instructions), new ChatMessage(ChatRole.User, user)],
                new ChatOptions { Tools = [..tools], MaxOutputTokens = MaxOutputTokens }, timeout.Token).ConfigureAwait(false);
            var text = response.Text?.Trim();
            if (string.IsNullOrEmpty(text)) return Fail($"the sub-agent gave no answer within {MaxIterations} iterations.");
            if (text.Length > MaxAnswerChars) text = text[..MaxAnswerChars] + "\n[answer truncated]";
            var u = response.Usage;
            return u?.TotalTokenCount is > 0 ? $"{text}\n[explore used {u.TotalTokenCount} tokens]" : text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail($"timed out after {(int)Timeout.TotalSeconds}s.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static string Fail(string message) => ToolOutput.Error(new Error("explore.failed", message));
}
