namespace Ass.Application.Models;

/// <summary>Merged settings (user profile overridden by project .ass/settings.json). Secrets only ever come from user-level settings or env.</summary>
public sealed record AssSettings
{
    public string? Provider { get; init; }                    // e.g. "anthropic", "openai", "azure-openai", "ollama"
    public string? Model { get; init; }
    public string? ApiKey { get; init; }                      // user-level only
    public string? Endpoint { get; init; }
    public int MaxContextWindowTokens { get; init; } = 200_000;
    public int MaxOutputTokens { get; init; } = 16_000;
    public int MaximumIterationsPerRequest { get; init; } = 50;
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];   // run without approval
    public IReadOnlyList<string> DeniedCommands { get; init; } = [];    // always rejected
    public TimeSpan ShellTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public int ShellMaxOutputBytes { get; init; } = 64 * 1024;
    public bool OfferGitInit { get; init; } = true;           // false after the user declines (remembered in project settings)
    public IReadOnlyList<string> TrustedSkillSets { get; init; } = []; // user-level only: "<dir>#<hash>"
}
public sealed record SessionMeta(string Id, DateTimeOffset UpdatedAt, string Provider, string Model, string ConfigHash, string? Title);
