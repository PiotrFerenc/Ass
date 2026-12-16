using System.ClientModel;
using Anthropic;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace Ass.Agent.Providers;

internal sealed class AnthropicChatClientProvider : IChatClientProvider
{
    public string Name => "anthropic";
    public bool RequiresApiKey => true;

    public Result<IChatClient> Create(AssSettings s)
    {
        var client = string.IsNullOrWhiteSpace(s.Endpoint)
            ? new AnthropicClient { ApiKey = s.ApiKey! }
            : new AnthropicClient { ApiKey = s.ApiKey!, BaseUrl = s.Endpoint };
        return Result<IChatClient>.Ok(client.AsIChatClient(s.Model!, s.MaxOutputTokens));
    }
}

internal sealed class OpenAiChatClientProvider : IChatClientProvider
{
    public string Name => "openai";
    public bool RequiresApiKey => true;

    public Result<IChatClient> Create(AssSettings s)
    {
        var options = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(s.Endpoint)) options.Endpoint = new Uri(s.Endpoint);
        var client = new OpenAIClient(new ApiKeyCredential(s.ApiKey!), options);
        return Result<IChatClient>.Ok(client.GetChatClient(s.Model!).AsIChatClient());
    }
}

internal sealed class OllamaChatClientProvider : IChatClientProvider
{
    public string Name => "ollama";
    public bool RequiresApiKey => false;

    public Result<IChatClient> Create(AssSettings s)
    {
        var uri = new Uri(string.IsNullOrWhiteSpace(s.Endpoint) ? "http://localhost:11434" : s.Endpoint);
        return Result<IChatClient>.Ok(new OllamaApiClient(uri, s.Model!));
    }
}
