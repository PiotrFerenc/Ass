using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Providers;

/// <summary>Strategy: creates a provider-specific <see cref="IChatClient"/> from settings.</summary>
public interface IChatClientFactory
{
    Result<IChatClient> Create(AssSettings settings);

    /// <summary>
    /// Client for auxiliary calls (commit messages, lessons): uses Ass:AuxiliaryModel (and Ass:AuxiliaryEndpoint, default Ass:Endpoint)
    /// when set, otherwise the session model. Validated exactly like <see cref="Create"/>.
    /// </summary>
    Result<IChatClient> CreateAuxiliary(AssSettings settings) =>
        string.IsNullOrWhiteSpace(settings.AuxiliaryModel)
            ? Create(settings)
            : Create(settings with
            {
                Model = settings.AuxiliaryModel.Trim(),
                Endpoint = string.IsNullOrWhiteSpace(settings.AuxiliaryEndpoint) ? settings.Endpoint : settings.AuxiliaryEndpoint,
            });
}

/// <summary>One LLM provider. Register additional implementations in DI to add providers.</summary>
public interface IChatClientProvider
{
    /// <summary>Lower-case provider name used in settings (e.g. "openai").</summary>
    string Name { get; }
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
        var name = settings.EffectiveProvider;
        if (!_providers.TryGetValue(name, out var provider))
            return Result<IChatClient>.Fail("provider.unknown", $"Unknown provider '{Printable(settings.Provider)}'. Known providers: {string.Join(", ", _providers.Keys.Order())}.");
        if (string.IsNullOrWhiteSpace(settings.Model))
            return Result<IChatClient>.Fail("provider.model_missing", "No model configured.");
        try
        {
            return provider.Create(settings);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException)
        {
            // Exception messages are never forwarded: they could echo endpoint or header content.
            return Result<IChatClient>.Fail("provider.invalid_config", $"Cannot create client for '{provider.Name}': {ex.GetType().Name}.");
        }
    }

    private static string Printable(string? s) => new((s ?? "").Take(40).Select(c => char.IsControl(c) ? '?' : c).ToArray());
}
