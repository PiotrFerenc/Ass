using System.Text.Json;
using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence;

internal sealed class SettingsProvider : ISettingsProvider
{
    internal static readonly string[] SecretKeys = ["ApiKey", "TrustedSkillSets"];
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] PropertyNames = typeof(AssSettings).GetProperties().Select(p => p.Name).ToArray();

    private readonly PersistenceOptions _options;
    private readonly ILogger<SettingsProvider> _logger;
    private readonly JsonSettingsFile _user;
    private readonly JsonSettingsFile _project;

    public SettingsProvider(IWorkspaceRoot root, PersistenceOptions options, ILogger<SettingsProvider> logger)
    {
        _options = options;
        _logger = logger;
        _user = new JsonSettingsFile(Path.Combine(options.ResolveUserConfigDirectory(), "settings.json"), true, logger);
        _project = new JsonSettingsFile(Path.Combine(root.RootPath, ".ass", "settings.json"), false, logger);
    }

    internal JsonSettingsFile UserFile => _user;

    public async Task<AssSettings> LoadAsync(CancellationToken ct)
    {
        var merged = new JsonObject();
        var user = await _user.ReadAsync(ct).ConfigureAwait(false);
        if (user is not null) Overlay(merged, user);

        var project = await _project.ReadAsync(ct).ConfigureAwait(false);
        if (project is not null)
        {
            foreach (var secret in SecretKeys)
            {
                var found = project.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, secret, StringComparison.OrdinalIgnoreCase));
                if (found is null) continue;
                project.Remove(found);
                _logger.LogWarning("Project settings file {Path} contains '{Key}', which is only allowed at user level; the entry was ignored.", _project.Path, secret);
            }
            Overlay(merged, project);
        }

        AssSettings settings;
        try { settings = merged.Deserialize<AssSettings>(ReadOptions) ?? new AssSettings(); }
        catch (JsonException ex)
        {
            _logger.LogWarning("Settings contain invalid values ({Reason}); falling back to defaults.", ex.Message);
            settings = new AssSettings();
        }

        // Environment overrides the user file for credentials.
        var key = _options.ReadEnv("ASS_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
            key = _options.ReadEnv(ProviderEnvVar(settings.Provider));
        if (!string.IsNullOrWhiteSpace(key)) settings = settings with { ApiKey = key };
        return settings;
    }

    private static string ProviderEnvVar(string? provider) => provider?.ToLowerInvariant() switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "openai" => "OPENAI_API_KEY",
        "azure-openai" => "AZURE_OPENAI_API_KEY",
        _ => "ASS_API_KEY",
    };

    private static void Overlay(JsonObject target, JsonObject source)
    {
        foreach (var (k, v) in source)
        {
            var canonical = Canonical(k);
            target[canonical] = v?.DeepClone();
        }
    }

    private static string Canonical(string key) =>
        PropertyNames.FirstOrDefault(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase)) ?? key;

    public Task SaveProjectSettingAsync(string key, object? value, CancellationToken ct)
    {
        var canonical = Canonical(key);
        if (SecretKeys.Contains(canonical, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"'{canonical}' must not be stored in the project settings file.");
        return _project.UpdateAsync(o => Set(o, canonical, value), ct);
    }

    public Task SaveUserSettingAsync(string key, object? value, CancellationToken ct) =>
        _user.UpdateAsync(o => Set(o, Canonical(key), value), ct);

    private static JsonObject Set(JsonObject o, string key, object? value)
    {
        var existing = o.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) o.Remove(existing);
        o[key] = value is null ? null : JsonSerializer.SerializeToNode(value);
        return o;
    }
}
