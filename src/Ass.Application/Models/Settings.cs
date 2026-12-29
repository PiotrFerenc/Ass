namespace Ass.Application.Models;

/// <summary>What is shown when the interactive program starts.</summary>
public enum BannerSetting { Compact, Full, None }

/// <summary>Colour theme; auto takes the terminal's background when it is known.</summary>
public enum ThemeSetting { Auto, Light, Dark }

/// <summary>Merged settings, section "Ass": appsettings.json beside the program &lt; environment variables.</summary>
public sealed record AssSettings
{
    public const string DefaultProvider = "openai";
    public string? Provider { get; init; }                    // optional; only "openai" (OpenAI-compatible endpoint) exists
    public string? Model { get; init; }
    public string? AuxiliaryModel { get; init; }             // optional cheaper model for auxiliary calls (commit messages, lessons); default: Model
    public string? AuxiliaryEndpoint { get; init; }          // optional endpoint for AuxiliaryModel; default: Endpoint (same headers and key)
    public string? ApiKey { get; init; }                      // optional (credentials may come from Headers); never logged
    public string? KnowledgeBasePath { get; init; }           // optional; directory the agent may search and read (read-only) with the knowledge_* tools
    public string? SharedLessonsPath { get; init; }           // optional; directory of lessons shared between repositories (read-only for the agent; /learn share writes to it)
    public string? Endpoint { get; init; }                    // base URL of the OpenAI-compatible API, default https://api.openai.com/v1
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase); // extra HTTP headers for every request; VALUES ARE SECRETS
    public int MaxContextWindowTokens { get; init; } = 200_000;
    public int MaxOutputTokens { get; init; } = 16_000;
    public int MaximumIterationsPerRequest { get; init; } = 50;
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];   // run without approval
    public IReadOnlyList<string> DeniedCommands { get; init; } = [];    // always rejected
    public TimeSpan ShellTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public int ShellMaxOutputBytes { get; init; } = 64 * 1024;
    public decimal? InputPricePerMillionTokens { get; init; }  // optional; cost on the status bar and /usage is shown only when both prices are set
    public decimal? OutputPricePerMillionTokens { get; init; }
    public decimal? CachedInputPricePerMillionTokens { get; init; } // optional; price of input tokens read from the endpoint's prompt cache; unset = they cost the input price
    public long? SessionTokenBudget { get; init; }             // optional; when the session total exceeds it the user is asked whether to continue
    public int CompactionThresholdPercent { get; init; } = 75; // context fill (last input tokens / MaxContextWindowTokens) at which compaction is offered; 0 disables the offer (/compact still works)
    public int WorkspaceIdleUnloadMinutes { get; init; } = 30; // minutes without use after which the loaded Roslyn workspace is dropped (the next use loads it again); 0 or negative keeps it for the whole session; read once at start
    public bool HistoryPruning { get; init; } = true;         // replace superseded/old tool results of earlier turns by one-line markers once the history is large; false keeps every result
    public BannerSetting Banner { get; init; } = BannerSetting.Compact; // start screen: a few lines, the same with the big logo, or nothing
    public ThemeSetting Theme { get; init; } = ThemeSetting.Auto; // written by /theme; the ASS_THEME environment variable wins over it
    public bool Notifications { get; init; } = true;          // terminal bell (and a desktop notification where the terminal is known to support it) when an approval waits or a long turn ends; interactive terminals only
    public bool OfferGitInit { get; init; } = true;           // computed: false when the current root is in Ass:GitInitDeclinedRoots
    public IReadOnlyList<string> TrustedSkillSets { get; init; } = []; // from appsettings.json (or env) only, never from the project: "<dir>#<hash>"

    /// <summary>Normalised provider name (lower-case); "openai" when not configured.</summary>
    public string EffectiveProvider => string.IsNullOrWhiteSpace(Provider) ? DefaultProvider : Provider.Trim().ToLowerInvariant();
}
public sealed record SessionMeta(string Id, DateTimeOffset UpdatedAt, string Provider, string Model, string ConfigHash, string? Title);
