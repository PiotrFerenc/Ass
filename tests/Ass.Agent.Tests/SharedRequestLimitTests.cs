using System.ClientModel;
using System.ClientModel.Primitives;
using Ass.Agent.Tools;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class SharedRequestLimitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private sealed class Response(int status) : PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => "";
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.FromString("");
        protected override PipelineResponseHeaders HeadersCore => throw new NotSupportedException();
        public override BinaryData BufferContent(CancellationToken ct = default) => Content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken ct = default) => new(Content);
        public override void Dispose() { }
    }

    /// <summary>An endpoint that refuses a request while <paramref name="capacity"/> others are running.</summary>
    private sealed class Endpoint(int capacity, int status) : IChatClient
    {
        private int _running;
        public int Refused, Most;
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var now = Interlocked.Increment(ref _running);
            try
            {
                await Task.Delay(20, ct);   // the others get in before the answer
                if (now > capacity) { Interlocked.Increment(ref Refused); throw new ClientResultException("refused", new Response(status)); }
                lock (this) Most = Math.Max(Most, now);
                await Task.Delay(20, ct);
                return new(new ChatMessage(ChatRole.Assistant, messages.Last().Text));
            }
            finally { Interlocked.Decrement(ref _running); }
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static Task<string[]> SendAsync(IChatClient client, int n, CancellationToken ct = default) =>
        Task.WhenAll(Enumerable.Range(0, n).Select(async i => (await client.GetResponseAsync([new ChatMessage(ChatRole.User, $"{i}")], null, ct)).Text)).WaitAsync(Patience);

    [Theory]
    [InlineData(1, 402)] [InlineData(1, 429)] [InlineData(2, 402)] [InlineData(3, 429)]
    public async Task Requests_refused_because_of_the_others_are_sent_again_with_fewer_at_a_time(int capacity, int status)
    {
        var endpoint = new Endpoint(capacity, status);
        var client = new SharedRequestLimit().Wrap(endpoint);
        Assert.Equal(["0", "1", "2", "3"], await SendAsync(client, 4));
        Assert.True(endpoint.Refused > 0);
        // What was learned holds: the next round is within what the endpoint accepts.
        endpoint.Refused = 0;
        Assert.Equal(["0", "1", "2", "3"], await SendAsync(client, 4));
        Assert.Equal(0, endpoint.Refused);
    }

    [Fact]
    public async Task Nothing_is_limited_while_nothing_is_refused()
    {
        var endpoint = new Endpoint(10, 429);
        await SendAsync(new SharedRequestLimit().Wrap(endpoint), 4);
        Assert.Equal(4, endpoint.Most);
    }

    [Fact]
    public async Task An_account_without_credit_ends_in_the_error_of_the_endpoint_for_every_request()
    {
        var endpoint = new Endpoint(0, 402);
        var client = new SharedRequestLimit().Wrap(endpoint);
        var all = Enumerable.Range(0, 4).Select(_ => Assert.ThrowsAsync<ClientResultException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "x")]))).ToList();
        foreach (var e in await Task.WhenAll(all).WaitAsync(Patience)) Assert.Equal(402, e.Status);
        Assert.InRange(endpoint.Refused, 4, 16);
    }

    [Fact]
    public async Task Other_errors_are_not_repeated_and_waiting_can_be_cancelled()
    {
        var broken = new Endpoint(0, 400);
        await Assert.ThrowsAsync<ClientResultException>(() => SendAsync(new SharedRequestLimit().Wrap(broken), 2));
        Assert.True(broken.Refused <= 2);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var stuck = new SharedRequestLimit().Wrap(new Stuck());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync(stuck, 3, cts.Token));
    }

    /// <summary>The first request never ends, the others are refused.</summary>
    private sealed class Stuck : IChatClient
    {
        private int _calls;
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1) await Task.Delay(Timeout.Infinite, ct);
            throw new ClientResultException("refused", new Response(429));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
