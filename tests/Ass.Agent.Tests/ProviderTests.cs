using Ass.Agent.Providers;
using Ass.Application.Models;

namespace Ass.Agent.Tests;

public class ProviderTests
{
    private static ChatClientFactory Factory() => new([new AnthropicChatClientProvider(), new OpenAiChatClientProvider(), new OllamaChatClientProvider()]);

    [Theory]
    [InlineData("anthropic")]
    [InlineData("OpenAI")]
    [InlineData("ollama")]
    public void Creates_client_for_known_providers(string provider)
    {
        var r = Factory().Create(new AssSettings { Provider = provider, Model = "m", ApiKey = "sk-secret" });
        Assert.True(r.IsSuccess, r.Error?.ToString());
        r.Value.Dispose();
    }

    [Fact]
    public void Ollama_does_not_need_key_but_cloud_providers_do()
    {
        var f = Factory();
        Assert.True(f.Create(new AssSettings { Provider = "ollama", Model = "m" }).IsSuccess);
        var r = f.Create(new AssSettings { Provider = "anthropic", Model = "m" });
        Assert.Equal("provider.api_key_missing", r.Error!.Code);
    }

    [Fact]
    public void Unknown_missing_provider_and_model_give_clear_errors_without_leaking_key()
    {
        var f = Factory();
        var unknown = f.Create(new AssSettings { Provider = "nope", Model = "m", ApiKey = "sk-secret" });
        Assert.Equal("provider.unknown", unknown.Error!.Code);
        Assert.DoesNotContain("sk-secret", unknown.Error.Message);
        Assert.Contains("anthropic", unknown.Error.Message);
        Assert.Equal("provider.missing", f.Create(new AssSettings { Model = "m" }).Error!.Code);
        Assert.Equal("provider.model_missing", f.Create(new AssSettings { Provider = "openai", ApiKey = "k" }).Error!.Code);
    }

    [Fact]
    public void Invalid_endpoint_is_reported_as_failure_not_exception()
    {
        var r = Factory().Create(new AssSettings { Provider = "openai", Model = "m", ApiKey = "sk-secret", Endpoint = "not a uri" });
        Assert.Equal("provider.invalid_config", r.Error!.Code);
        Assert.DoesNotContain("sk-secret", r.Error.Message);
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
        public bool RequiresApiKey => false;
        public Ass.Domain.Common.Result<Microsoft.Extensions.AI.IChatClient> Create(AssSettings s) => new FakeChatClient();
    }
}
