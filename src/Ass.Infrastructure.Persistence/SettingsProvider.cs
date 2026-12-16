using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence;

/// <summary>
/// Settings from Microsoft.Extensions.Configuration, section "Ass". Priority (low to high): appsettings.json beside the program,
/// appsettings.user.json in the user config dir, environment variables (ASS_ prefix, "__" = section separator), plus the
/// ASS_API_KEY / OPENAI_API_KEY shortcuts. Only the user file is ever written.
/// </summary>
internal sealed class SettingsProvider : ISettingsProvider
{
    internal const string SectionName = "Ass";
    internal const string GitInitDeclinedKey = "GitInitDeclinedRoots";
    internal const string TrustedKey = "TrustedSkillSets";

    private static readonly string[] PropertyNames =
        [.. typeof(AssSettings).GetProperties().Select(p => p.Name), GitInitDeclinedKey];

    private readonly PersistenceOptions _options;
    private readonly IWorkspaceRoot _root;
    private readonly ILogger<SettingsProvider> _logger;
    private readonly JsonSettingsFile _program;
    private readonly JsonSettingsFile _user;

    public SettingsProvider(IWorkspaceRoot root, PersistenceOptions options, ILogger<SettingsProvider> logger)
    {
        _root = root;
        _options = options;
        _logger = logger;
        _program = new JsonSettingsFile(options.ResolveAppSettingsFile(), false, logger);
        _user = new JsonSettingsFile(options.ResolveUserSettingsFile(), true, logger);
    }

    internal JsonSettingsFile UserFile => _user;

    public async Task<AssSettings> LoadAsync(CancellationToken ct)
    {
        var program = await _program.ReadAsync(ct).ConfigureAwait(false);
        if (program is not null && Section(program, create: false) is { } progSection && Remove(progSection, TrustedKey))
            _logger.LogWarning("Settings file {Path} contains '{Key}', which is only honoured in the user override file; the entry was ignored.", _program.Path, TrustedKey);
        var user = await _user.ReadAsync(ct).ConfigureAwait(false);

        var builder = new ConfigurationBuilder();
        AddJson(builder, program);
        AddJson(builder, user);
        AddEnvironment(builder);
        var section = builder.Build().GetSection(SectionName);

        AssSettings settings;
        try { settings = section.Get<AssSettings>() ?? new AssSettings(); }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Settings contain invalid values ({Reason}); falling back to defaults.", ex.Message);
            settings = new AssSettings();
        }

        var declined = section.GetSection(GitInitDeclinedKey).Get<string[]>() ?? [];
        var current = CanonicalRoot(_root.RootPath);
        var trusted = user is not null && Section(user, create: false) is { } us && Find(us, TrustedKey) is JsonArray arr
            ? arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList()
            : [];
        settings = settings with
        {
            OfferGitInit = !declined.Any(d => !string.IsNullOrWhiteSpace(d) && SamePath(CanonicalRoot(d), current)),
            TrustedSkillSets = trusted,
        };

        // Key shortcut variables win over files.
        var key = _options.ReadEnv("ASS_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) key = _options.ReadEnv("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(key)) settings = settings with { ApiKey = key };
        return settings;
    }

    private void AddEnvironment(ConfigurationBuilder builder)
    {
        if (_options.Environment is null) { builder.AddEnvironmentVariables(PersistenceOptions.EnvironmentPrefix); return; }
        // Same rules as AddEnvironmentVariables(prefix): case-insensitive prefix stripped, "__" becomes ":".
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in _options.Environment)
            if (k.StartsWith(PersistenceOptions.EnvironmentPrefix, StringComparison.OrdinalIgnoreCase) && k.Length > PersistenceOptions.EnvironmentPrefix.Length)
                map[k[PersistenceOptions.EnvironmentPrefix.Length..].Replace("__", ":")] = v;
        builder.AddInMemoryCollection(map);
    }

    private static void AddJson(ConfigurationBuilder builder, JsonObject? o)
    {
        if (o is null) return;
        builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(o.ToJsonString())));
    }

    public Task SaveUserSettingAsync(string key, object? value, CancellationToken ct) =>
        _user.UpdateAsync(o => { Set(Section(o, create: true)!, Canonical(key), value); return o; }, ct);

    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct)
    {
        var canonical = CanonicalRoot(rootPath);
        return _user.UpdateAsync(o =>
        {
            var section = Section(o, create: true)!;
            var name = Find(section, GitInitDeclinedKey, out var existing) ?? GitInitDeclinedKey;
            var arr = existing as JsonArray ?? new JsonArray();
            if (!arr.Any(n => n is JsonValue v && v.TryGetValue<string>(out var s) && SamePath(CanonicalRoot(s), canonical)))
                arr.Add(canonical);
            section[name] = arr;
            return o;
        }, ct);
    }

    internal Task AddTrustedSkillSetAsync(string key, CancellationToken ct) =>
        _user.UpdateAsync(o =>
        {
            var section = Section(o, create: true)!;
            var name = Find(section, TrustedKey, out var existing) ?? TrustedKey;
            var arr = existing as JsonArray ?? new JsonArray();
            if (!arr.Any(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s == key)) arr.Add(key);
            section[name] = arr;
            return o;
        }, ct);

    internal async Task<bool> IsTrustedAsync(string key, CancellationToken ct)
    {
        var o = await _user.ReadAsync(ct).ConfigureAwait(false);
        return o is not null && Section(o, create: false) is { } s && Find(s, TrustedKey) is JsonArray arr
            && arr.Any(n => n is JsonValue v && v.TryGetValue<string>(out var x) && x == key);
    }

    // ---- helpers ----

    private static JsonObject? Section(JsonObject root, bool create)
    {
        if (Find(root, SectionName, out var existing) is { } name)
        {
            if (existing is JsonObject o) return o;
            if (!create) return null;
            var replaced = new JsonObject();
            root[name] = replaced;
            return replaced;
        }
        if (!create) return null;
        var fresh = new JsonObject();
        root[SectionName] = fresh;
        return fresh;
    }

    private static string? Find(JsonObject o, string key, out JsonNode? value)
    {
        foreach (var kv in o)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) { value = kv.Value; return kv.Key; }
        value = null;
        return null;
    }

    private static JsonNode? Find(JsonObject o, string key) { Find(o, key, out var v); return v; }

    private static bool Remove(JsonObject o, string key)
    {
        var name = Find(o, key, out _);
        return name is not null && o.Remove(name);
    }

    private static string Canonical(string key) =>
        PropertyNames.FirstOrDefault(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase)) ?? key;

    private static void Set(JsonObject o, string key, object? value)
    {
        Remove(o, key);
        o[key] = value is null ? null : JsonSerializer.SerializeToNode(value);
    }

    internal static string CanonicalRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return trimmed.Length == 0 ? full : trimmed;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
