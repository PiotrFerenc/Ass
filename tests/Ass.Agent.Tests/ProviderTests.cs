using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using Ass.Agent.Providers;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class ProviderTests
{
    private static ChatClientFactory Factory() => new([new OpenAiChatClientProvider()]);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            const string body = """{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<HttpRequestMessage> Send(AssSettings s)
    {
        var handler = new CapturingHandler();
        var provider = new OpenAiChatClientProvider(null, new HttpClientPipelineTransport(new HttpClient(handler)));
        var r = provider.Create(s);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        using var client = r.Value;
        await client.GetResponseAsync("hello");
        return Assert.Single(handler.Requests);
    }

    private sealed class FlakyHandler(params HttpStatusCode[] failuresFirst) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var i = Calls++;
            if (i < failuresFirst.Length) return Task.FromResult(new HttpResponseMessage(failuresFirst[i]) { Content = new StringContent("{\"error\":{\"message\":\"busy\"}}", Encoding.UTF8, "application/json") });
            const string body = """{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>The library policy with the waiting removed, so retries can be tested quickly.</summary>
    private sealed class ImmediateRetryPolicy(int maxRetries) : ClientRetryPolicy(maxRetries)
    {
        protected override TimeSpan GetNextDelay(PipelineMessage message, int tryCount) => TimeSpan.Zero;
    }

    private static IChatClient FlakyClient(FlakyHandler handler)
    {
        var provider = new OpenAiChatClientProvider(null, new HttpClientPipelineTransport(new HttpClient(handler)), new ImmediateRetryPolicy(OpenAiChatClientProvider.MaxRetries));
        var r = provider.Create(new AssSettings { Model = "m", ApiKey = "k" });
        Assert.True(r.IsSuccess, r.Error?.ToString());
        return r.Value;
    }

    [Fact]
    public async Task Transient_failures_are_retried_before_the_request_fails()
    {
        var handler = new FlakyHandler(HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests);
        using var client = FlakyClient(handler);
        var response = await client.GetResponseAsync("hello");
        Assert.Equal("hi", response.Text);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Retries_are_bounded_and_client_errors_are_not_retried()
    {
        var always = new FlakyHandler(Enumerable.Repeat(HttpStatusCode.ServiceUnavailable, 20).ToArray());
        using var client = FlakyClient(always);
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync("hello"));
        Assert.Equal(OpenAiChatClientProvider.MaxRetries + 1, always.Calls);

        var bad = new FlakyHandler(HttpStatusCode.BadRequest);
        using var client2 = FlakyClient(bad);
        await Assert.ThrowsAnyAsync<Exception>(() => client2.GetResponseAsync("hello"));
        Assert.Equal(1, bad.Calls);
    }

    [Fact]
    public void The_timeout_is_per_network_operation_and_generous()
    {
        // An idle timeout, never a limit on the whole (streamed) answer: see OpenAiChatClientProvider.NetworkIdleTimeout.
        Assert.True(OpenAiChatClientProvider.NetworkIdleTimeout >= TimeSpan.FromMinutes(2));
        Assert.InRange(OpenAiChatClientProvider.MaxRetries, 1, 5);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("OpenAI")]
    public void Provider_is_optional_and_case_insensitive(string? provider)
    {
        var r = Factory().Create(new AssSettings { Provider = provider, Model = "m" });
        Assert.True(r.IsSuccess, r.Error?.ToString());
        r.Value.Dispose();
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("ollama")]
    [InlineData("openrouter")]
    public void Other_providers_are_rejected_listing_openai(string provider)
    {
        var r = Factory().Create(new AssSettings { Provider = provider, Model = "m", ApiKey = "sk-secret" });
        Assert.Equal("provider.unknown", r.Error!.Code);
        Assert.Contains("openai", r.Error.Message);
        Assert.DoesNotContain("sk-secret", r.Error.Message);
    }

    [Fact]
    public void Missing_model_is_an_error()
    {
        Assert.Equal("provider.model_missing", Factory().Create(new AssSettings()).Error!.Code);
    }

    [Theory]
    [InlineData("not a uri")]
    [InlineData("ftp://host/v1")]
    [InlineData("/relative")]
    [InlineData("https://user:pw@host/v1")]
    public void Invalid_endpoint_is_reported_as_failure_without_leaking(string endpoint)
    {
        var r = Factory().Create(new AssSettings { Model = "m", ApiKey = "sk-secret", Endpoint = endpoint });
        Assert.Equal("provider.invalid_config", r.Error!.Code);
        Assert.DoesNotContain("sk-secret", r.Error.Message);
        Assert.DoesNotContain("pw@", r.Error.Message);
    }

    [Fact]
    public async Task Default_endpoint_and_placeholder_key_when_nothing_configured()
    {
        var req = await Send(new AssSettings { Model = "m" });
        Assert.StartsWith("https://api.openai.com/v1/", req.RequestUri!.ToString());
        Assert.Equal("Bearer " + OpenAiChatClientProvider.PlaceholderKey, req.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Custom_endpoint_and_headers_are_applied_to_every_request()
    {
        var req = await Send(new AssSettings { Model = "m", ApiKey = "k1", Endpoint = "https://llm.internal.example/v1", Headers = { ["X-Tenant"] = "acme", ["X-Gateway-Key"] = "gw" } });
        Assert.Equal("llm.internal.example", req.RequestUri!.Host);
        Assert.Equal("acme", Assert.Single(req.Headers.GetValues("X-Tenant")));
        Assert.Equal("gw", Assert.Single(req.Headers.GetValues("X-Gateway-Key")));
        Assert.Equal("Bearer k1", req.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Authorization_header_overrides_key_and_placeholder_is_not_sent()
    {
        var req = await Send(new AssSettings { Model = "m", Headers = { ["Authorization"] = "Token corp-gw-token" } });
        Assert.Equal("Token corp-gw-token", Assert.Single(req.Headers.GetValues("Authorization")));
        Assert.DoesNotContain(OpenAiChatClientProvider.PlaceholderKey, string.Join(",", req.Headers.GetValues("Authorization")));

        var withKey = await Send(new AssSettings { Model = "m", ApiKey = "real-key", Headers = { ["authorization"] = "Token other" } });
        Assert.Equal("Token other", Assert.Single(withKey.Headers.GetValues("Authorization")));
    }

    [Theory]
    [InlineData("Bad Name", "s3cr3t-val")]
    [InlineData("X:Colon", "s3cr3t-val")]
    [InlineData("", "s3cr3t-val")]
    [InlineData("Host", "s3cr3t-val")]
    [InlineData("content-length", "s3cr3t-val")]
    [InlineData("X-A", "line1\r\nX-Injected: 1")]
    [InlineData("X-A", "nul\0")]
    public void Bad_headers_fail_without_echoing_values(string name, string value)
    {
        var r = Factory().Create(new AssSettings { Model = "m", Headers = { [name] = value } });
        Assert.Equal("provider.invalid_config", r.Error!.Code);
        Assert.DoesNotContain("s3cr3t-val", r.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("line1", r.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Injected", r.Error.Message);
    }

    [Fact]
    public void Too_many_or_too_long_headers_fail()
    {
        var many = new AssSettings { Model = "m" };
        for (var i = 0; i < HeaderValidator.MaxCount + 1; i++) many.Headers["X-H" + i] = "v";
        Assert.Equal("provider.invalid_config", Factory().Create(many).Error!.Code);

        var longValue = new string('a', HeaderValidator.MaxValueLength + 1);
        var r = Factory().Create(new AssSettings { Model = "m", Headers = { ["X-Long"] = longValue } });
        Assert.Equal("provider.invalid_config", r.Error!.Code);
        Assert.DoesNotContain(longValue, r.Error.Message);
    }

    [Fact]
    public void Display_host_strips_userinfo_path_and_query()
    {
        Assert.Equal("llm.internal.example:8443", OpenAiChatClientProvider.DisplayHost("https://llm.internal.example:8443/v1?token=abc"));
        Assert.Equal("api.openai.com", OpenAiChatClientProvider.DisplayHost(null));
        Assert.Equal("(invalid endpoint)", OpenAiChatClientProvider.DisplayHost("https://u:p@h/v1"));
    }

    [Fact]
    public void Custom_provider_can_be_added_to_registry()
    {
        var f = new ChatClientFactory([new FakeProvider()]);
        Assert.True(f.Create(new AssSettings { Provider = "fake", Model = "m" }).IsSuccess);
    }

    private sealed class FakeProvider : IChatClientProvider
    {
        public string Name => "fake";
        public Ass.Domain.Common.Result<IChatClient> Create(AssSettings s) => new FakeChatClient();
    }
}
