using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence;

/// <summary>
/// Settings from Microsoft.Extensions.Configuration, section "Ass". Priority (low to high): the single appsettings.json beside the
/// program, environment variables (ASS_ prefix, "__" = section separator), plus the ASS_API_KEY / OPENAI_API_KEY shortcuts.
/// Runtime writes (/model, declined git init, trusted skill sets) go to that same appsettings.json; never ApiKey or Headers.
/// Changes are visible immediately: every LoadAsync checks the file's modification time and size (and the ASS_ environment variables) and
/// re-reads only when something changed; if the file is read-only, changes live in memory for the process.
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
    private readonly JsonSettingsFile _file;

    public SettingsProvider(IWorkspaceRoot root, PersistenceOptions options, ILogger<SettingsProvider> logger)
    {
        _root = root;
        _options = options;
        _logger = logger;
        _file = new JsonSettingsFile(options.ResolveAppSettingsFile(), logger, options.WriteWarning);
    }

    /// <summary>Everything derived from one read of the file and the environment. Immutable; replaced as a whole.</summary>
    private sealed record Loaded(JsonSettingsFile.Stamp Stamp, string EnvironmentKey, DateTime ReadAtUtc, AssSettings Settings, List<string> Trusted);

    private Loaded? _loaded;

    /// <summary>
    /// The parsed settings, re-read only when the file's stamp (existence, modification time, size, own writes) or the ASS_ environment
    /// changed since the last read. A file modified within the last moments is always re-read (see <see cref="JsonSettingsFile.Stamp.IsTooFreshToTrust"/>).
    /// </summary>
    private async Task<Loaded> GetAsync(CancellationToken ct)
    {
        var stamp = _file.GetStamp();   // before the read: a change that lands in between gives a newer stamp next time
        var environmentKey = EnvironmentKey();
        var cached = _loaded;
        if (cached is not null && cached.Stamp == stamp && cached.EnvironmentKey == environmentKey && !stamp.IsTooFreshToTrust(cached.ReadAtUtc))
            return cached;

        var readAt = DateTime.UtcNow;
        var doc = await _file.ReadAsync(ct).ConfigureAwait(false);
        var builder = new ConfigurationBuilder();
        AddJson(builder, doc);
        AddEnvironment(builder);
        var section = builder.Build().GetSection(SectionName);
        var settings = Bind(ref section);

        var declined = section.GetSection(GitInitDeclinedKey).Get<string[]>() ?? [];
        var current = CanonicalRoot(_root.RootPath);
        var trusted = ReadTrusted(section);
        settings = settings with
        {
            OfferGitInit = !declined.Any(d => !string.IsNullOrWhiteSpace(d) && SamePath(CanonicalRoot(d), current)),
            TrustedSkillSets = trusted.AsReadOnly(),
        };
        return _loaded = new Loaded(stamp, environmentKey, readAt, settings, trusted);
    }

    public async Task<AssSettings> LoadAsync(CancellationToken ct)
    {
        var loaded = await GetAsync(ct).ConfigureAwait(false);
        // The cached instance is shared, so the one mutable member is handed out as a copy.
        var settings = loaded.Settings with { Headers = new Dictionary<string, string>(loaded.Settings.Headers, loaded.Settings.Headers.Comparer) };

        // Key shortcut variables win over files. Read every time: cheap, and they are not part of the cached state.
        var key = _options.ReadEnv("ASS_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) key = _options.ReadEnv("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(key)) settings = settings with { ApiKey = key };
        return settings;
    }

    /// <summary>The ASS_ variables that feed the configuration, as one comparable string (they can change while the process runs).</summary>
    private string EnvironmentKey()
    {
        var pairs = new List<string>();
        if (_options.Environment is { } fake)
        {
            foreach (var (k, v) in fake)
                if (k.StartsWith(PersistenceOptions.EnvironmentPrefix, StringComparison.OrdinalIgnoreCase)) pairs.Add(k + "=" + v);
        }
        else
        {
            foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
                if (e.Key is string k && k.StartsWith(PersistenceOptions.EnvironmentPrefix, StringComparison.OrdinalIgnoreCase)) pairs.Add(k + "=" + e.Value);
        }
        if (pairs.Count == 0) return "";
        pairs.Sort(StringComparer.Ordinal);
        return string.Join('\0', pairs);
    }

    /// <summary>
    /// Binds the section. A value that cannot be converted (a word where a number belongs) makes the binder reject the whole section;
    /// instead of losing every setting, each top-level key is tried alone, the ones that fail are left at their defaults and named in
    /// one warning (names only: a value may be a secret), and <paramref name="section"/> is replaced by the section without them.
    /// </summary>
    private AssSettings Bind(ref IConfigurationSection section)
    {
        try { return section.Get<AssSettings>() ?? new AssSettings(); }
        catch (InvalidOperationException) { }

        var entries = section.AsEnumerable().Where(e => e.Value is not null).ToList();
        string Top(string path) => path[(SectionName.Length + 1)..].Split(':')[0];
        static IConfigurationSection Build(IEnumerable<KeyValuePair<string, string?>> pairs) =>
            new ConfigurationBuilder().AddInMemoryCollection(pairs).Build().GetSection(SectionName);

        var invalid = new List<string>();
        foreach (var group in entries.Where(e => e.Key.Length > SectionName.Length).GroupBy(e => Top(e.Key), StringComparer.OrdinalIgnoreCase))
        {
            try { Build(group).Get<AssSettings>(); }
            catch (InvalidOperationException) { invalid.Add(group.Key); }
        }
        _logger.LogWarning("Settings contain invalid values for {Keys}; these keys use their defaults.", string.Join(", ", invalid.Order(StringComparer.OrdinalIgnoreCase)));
        section = Build(entries.Where(e => e.Key.Length <= SectionName.Length || !invalid.Contains(Top(e.Key), StringComparer.OrdinalIgnoreCase)));
        try { return section.Get<AssSettings>() ?? new AssSettings(); }
        catch (InvalidOperationException ex)
        {
            // Not attributable to single keys: keep the old behaviour rather than fail the start.
            _logger.LogWarning("Settings contain invalid values ({Reason}); falling back to defaults.", ex.GetType().Name);
            return new AssSettings();
        }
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

    private static List<string> ReadTrusted(IConfigurationSection section) =>
        (section.GetSection(TrustedKey).Get<string[]>() ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

    public Task SaveSettingAsync(string key, object? value, CancellationToken ct)
    {
        var name = Canonical(key);
        var top = name.Split(':', '.')[0];
        if (string.Equals(top, "ApiKey", StringComparison.OrdinalIgnoreCase) || string.Equals(top, "Headers", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("ApiKey and Headers are secrets and are never written by the program; set them by hand or via environment variables.", nameof(key));
        return _file.UpdateAsync(o => { Set(Section(o, create: true)!, name, value); return o; }, ct);
    }

    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct)
    {
        var canonical = CanonicalRoot(rootPath);
        return _file.UpdateAsync(o =>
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
        _file.UpdateAsync(o =>
        {
            var section = Section(o, create: true)!;
            var name = Find(section, TrustedKey, out var existing) ?? TrustedKey;
            var arr = existing as JsonArray ?? new JsonArray();
            if (!arr.Any(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s == key)) arr.Add(key);
            section[name] = arr;
            return o;
        }, ct);

    internal async Task<bool> IsTrustedAsync(string key, CancellationToken ct) =>
        (await GetAsync(ct).ConfigureAwait(false)).Trusted.Contains(key);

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
