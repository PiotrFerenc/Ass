using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

/// <summary>
/// Pins what the cost formula and <c>/usage</c> rely on, against the real OpenAI client stack fed with canned Chat Completions answers:
/// <c>usage.prompt_tokens_details.cached_tokens</c> arrives as the cached input count, and the input count stays the full
/// <c>prompt_tokens</c> (cached tokens are a part of it, not an addition).
/// </summary>
public class CachedUsageWireTests
{
    private const string Usage = """{"prompt_tokens":2000,"completion_tokens":30,"total_tokens":2030,"prompt_tokens_details":{"cached_tokens":1536}}""";

    private sealed class CannedHandler(string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
    }

    private static IChatClient Client(string body, string mediaType)
    {
        var provider = new OpenAiChatClientProvider(null, new HttpClientPipelineTransport(new HttpClient(new CannedHandler(body, mediaType))));
        var r = provider.Create(new AssSettings { Model = "m" });
        Assert.True(r.IsSuccess, r.Error?.ToString());
        return r.Value;
    }

    [Fact]
    public async Task Cached_tokens_of_a_plain_response_are_reported_and_included_in_the_input_count()
    {
        using var client = Client("""{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":""" + Usage + "}", "application/json");

        var usage = (await client.GetResponseAsync("hello")).Usage;

        Assert.NotNull(usage);
        Assert.Equal(2000, usage.InputTokenCount);
        Assert.Equal(30, usage.OutputTokenCount);
        Assert.Equal(1536, TokenUsage.CachedInput(usage));
    }

    [Fact]
    public async Task Cached_tokens_of_a_streamed_response_are_reported_too()
    {
        // The agent streams: usage comes in the last chunk (the client asks for it with stream_options.include_usage).
        var sse = new StringBuilder()
            .Append("data: ").Append("""{"id":"x","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"hi"},"finish_reason":null}]}""").Append("\n\n")
            .Append("data: ").Append("""{"id":"x","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""").Append("\n\n")
            .Append("data: ").Append("""{"id":"x","object":"chat.completion.chunk","created":1,"model":"m","choices":[],"usage":""" + Usage + "}").Append("\n\n")
            .Append("data: [DONE]\n\n").ToString();
        using var client = Client(sse, "text/event-stream");

        var details = new List<UsageDetails>();
        await foreach (var update in client.GetStreamingResponseAsync("hello"))
            details.AddRange(update.Contents.OfType<UsageContent>().Select(u => u.Details));

        var usage = Assert.Single(details);
        Assert.Equal(2000, usage.InputTokenCount);
        Assert.Equal(1536, TokenUsage.CachedInput(usage));
    }
}
