using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence;

/// <summary>Pure helper for FR-S2: detects sessions saved under a different agent configuration.</summary>
public static class SessionCompatibility
{
    public static string Compute(string provider, string model, string instructionsVersion, params string[] extra)
    {
        var sb = new StringBuilder();
        foreach (var part in new[] { provider, model, instructionsVersion }.Concat(extra))
            sb.Append(part.Length).Append(':').Append(part).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static bool IsCompatible(SessionMeta meta, string provider, string model, string instructionsVersion, params string[] extra) =>
        string.Equals(meta.ConfigHash, Compute(provider, model, instructionsVersion, extra), StringComparison.Ordinal);
}

internal sealed partial class SessionStore : ISessionStore, ISessionSummaryStore
{
    private sealed record Envelope(SessionMeta Meta, string Serialized);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex IdPattern();

    private readonly string _dir;
    private readonly ILogger<SessionStore> _logger;

    public SessionStore(IWorkspaceRoot root, ILogger<SessionStore> logger)
    {
        _dir = Path.Combine(root.RootPath, ".ass", "sessions");
        _logger = logger;
    }

    internal static bool IsValidId(string id) => IdPattern().IsMatch(id);

    private string PathFor(string id) => Path.Combine(_dir, id + ".json");
    private string SummaryPathFor(string id) => Path.Combine(_dir, id + ".summary.md");

    public async Task<string> SaveSummaryAsync(string sessionId, string summary, CancellationToken ct)
    {
        if (!IsValidId(sessionId)) throw new ArgumentException("Invalid session id.", nameof(sessionId));
        Directory.CreateDirectory(_dir);
        var path = SummaryPathFor(sessionId);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, summary, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        return Path.Combine(".ass", "sessions", sessionId + ".summary.md").Replace('\\', '/');
    }

    public async Task<string?> LoadSummaryAsync(string sessionId, CancellationToken ct)
    {
        if (!IsValidId(sessionId)) return null;
        var path = SummaryPathFor(sessionId);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null;
    }

    public async Task SaveAsync(SessionMeta meta, string serializedSession, CancellationToken ct)
    {
        if (!IsValidId(meta.Id)) throw new ArgumentException("Invalid session id.", nameof(meta));
        Directory.CreateDirectory(_dir);
        var path = PathFor(meta.Id);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(new Envelope(meta, serializedSession)), ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    public async Task<(SessionMeta Meta, string Serialized)?> LoadAsync(string id, CancellationToken ct)
    {
        if (!IsValidId(id)) return null;
        var path = PathFor(id);
        if (!File.Exists(path)) return null;
        var env = await ReadAsync(path, ct).ConfigureAwait(false);
        return env is null ? null : (env.Meta, env.Serialized);
    }

    public async Task<IReadOnlyList<SessionMeta>> ListAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_dir)) return [];
        var list = new List<SessionMeta>();
        foreach (var file in Directory.EnumerateFiles(_dir, "*.json"))
        {
            var env = await ReadAsync(file, ct).ConfigureAwait(false);
            if (env is not null) list.Add(env.Meta);
        }
        return list.OrderByDescending(m => m.UpdatedAt).ToList();
    }

    private async Task<Envelope?> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            var env = JsonSerializer.Deserialize<Envelope>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            if (env?.Meta is null || env.Serialized is null || !IsValidId(env.Meta.Id)
                || !string.Equals(env.Meta.Id + ".json", Path.GetFileName(path), StringComparison.Ordinal))
                throw new JsonException("Invalid session envelope.");
            return env;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            _logger.LogWarning("Skipping corrupted session file {Path} ({Reason}).", path, ex.GetType().Name);
            return null;
        }
    }
}
