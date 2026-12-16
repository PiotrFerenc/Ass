using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Providers;

/// <summary>Strategy: creates a provider-specific <see cref="IChatClient"/> from settings.</summary>
public interface IChatClientFactory
{
    Result<IChatClient> Create(AssSettings settings);
}

/// <summary>One LLM provider. Register additional implementations in DI to add providers.</summary>
public interface IChatClientProvider
{
    /// <summary>Lower-case provider name used in settings (e.g. "anthropic").</summary>
    string Name { get; }
    bool RequiresApiKey { get; }
    Result<IChatClient> Create(AssSettings settings);
}

/// <summary>Registry of providers. Errors never contain the API key.</summary>
internal sealed class ChatClientFactory : IChatClientFactory
{
    private readonly Dictionary<string, IChatClientProvider> _providers;

    public ChatClientFactory(IEnumerable<IChatClientProvider> providers)
    {
        _providers = new(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers) _providers[p.Name] = p;
    }

    public IReadOnlyCollection<string> ProviderNames => _providers.Keys;

    public Result<IChatClient> Create(AssSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Provider))
            return Result<IChatClient>.Fail("provider.missing", $"No provider configured. Known providers: {string.Join(", ", _providers.Keys.Order())}.");
        if (!_providers.TryGetValue(settings.Provider.Trim(), out var provider))
            return Result<IChatClient>.Fail("provider.unknown", $"Unknown provider '{settings.Provider}'. Known providers: {string.Join(", ", _providers.Keys.Order())}.");
        if (string.IsNullOrWhiteSpace(settings.Model))
            return Result<IChatClient>.Fail("provider.model_missing", "No model configured.");
        if (provider.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
            return Result<IChatClient>.Fail("provider.api_key_missing", $"Provider '{provider.Name}' requires an API key (user-level settings or environment).");
        try
        {
            return provider.Create(settings);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException)
        {
            // Message may be provider-specific; the key is never part of our own messages.
            return Result<IChatClient>.Fail("provider.invalid_config", $"Cannot create client for '{provider.Name}': {ex.GetType().Name}.");
        }
    }
}
