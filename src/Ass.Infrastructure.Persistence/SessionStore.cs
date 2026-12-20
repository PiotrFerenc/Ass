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

/// <summary>
/// One file per session, <c>.ass/sessions/&lt;id&gt;.json</c>, plus a small <c>&lt;id&gt;.meta.json</c> used only for listing.
/// <para>
/// File format: <c>{"Meta":{...},"Session":&lt;the session JSON as is&gt;}</c>. The session is embedded as a raw JSON value, so nothing is
/// escaped and the transcript is copied once on the way to disk. Files written by earlier versions hold it as an escaped string,
/// <c>{"Meta":{...},"Serialized":"..."}</c>; both forms are read, and the string form is still written for a payload that is not a
/// single JSON value (the port accepts any string and returns exactly what it was given).
/// </para>
/// </summary>
internal sealed partial class SessionStore : ISessionStore, ISessionSummaryStore
{
    private sealed record Envelope(SessionMeta Meta, string Serialized);

    private const string MetaSuffix = ".meta.json";
    private const int MaxDepth = 512;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
    private string MetaPathFor(string id) => Path.Combine(_dir, id + MetaSuffix);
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
        var metaJson = JsonSerializer.SerializeToUtf8Bytes(meta);
        var raw = TryEncodeRawJson(serializedSession);
        await WriteAtomicAsync(PathFor(meta.Id), async stream =>
        {
            await stream.WriteAsync("{\"Meta\":"u8.ToArray(), ct).ConfigureAwait(false);
            await stream.WriteAsync(metaJson, ct).ConfigureAwait(false);
            if (raw is not null)
            {
                await stream.WriteAsync(",\"Session\":"u8.ToArray(), ct).ConfigureAwait(false);
                await stream.WriteAsync(raw, ct).ConfigureAwait(false);
            }
            else
            {
                await stream.WriteAsync(",\"Serialized\":"u8.ToArray(), ct).ConfigureAwait(false);
                await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(serializedSession), ct).ConfigureAwait(false);
            }
            await stream.WriteAsync("}"u8.ToArray(), ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        // Written after the session file, so a meta file is never newer than the content it describes unless it describes it.
        await TryWriteMetaAsync(meta.Id, metaJson, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// UTF-8 bytes of <paramref name="text"/> when it is exactly one JSON value that reads back character for character
    /// (no surrounding whitespace, no lone surrogates, within the depth the reader accepts); otherwise null.
    /// </summary>
    private static byte[]? TryEncodeRawJson(string text)
    {
        if (text.Length == 0 || char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])) return null;
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(text); }
        catch (EncoderFallbackException) { return null; }
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxDepth });
            if (!reader.Read()) return null;
            reader.Skip();
            return reader.BytesConsumed == bytes.Length && !reader.Read() ? bytes : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task WriteAtomicAsync(string path, Func<Stream, Task> write)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                await write(stream).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private async Task TryWriteMetaAsync(string id, byte[] metaJson, CancellationToken ct)
    {
        try { await WriteAtomicAsync(MetaPathFor(id), s => s.WriteAsync(metaJson, ct).AsTask()).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Listing falls back to the session file itself (a missing or older meta file is never trusted).
            _logger.LogDebug("Could not write session meta file for {Id} ({Reason}).", id, ex.GetType().Name);
        }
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
            var name = Path.GetFileName(file);
            if (name.EndsWith(MetaSuffix, StringComparison.Ordinal)) continue;
            var id = name[..^".json".Length];
            if (IsValidId(id) && await TryReadMetaAsync(id, file, ct).ConfigureAwait(false) is { } meta) { list.Add(meta); continue; }

            // No usable meta file (session written by an earlier version, or the meta write failed): read the session file
            // and leave a meta file behind so the next listing does not have to.
            var env = await ReadAsync(file, ct).ConfigureAwait(false);
            if (env is null) continue;
            list.Add(env.Meta);
            await TryWriteMetaAsync(env.Meta.Id, JsonSerializer.SerializeToUtf8Bytes(env.Meta), ct).ConfigureAwait(false);
        }
        return list.OrderByDescending(m => m.UpdatedAt).ToList();
    }

    /// <summary>The meta file of a session, unless it is missing, unreadable, for another id, or older than the session file.</summary>
    private async Task<SessionMeta?> TryReadMetaAsync(string id, string sessionFile, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(MetaPathFor(id));
            if (!info.Exists || info.LastWriteTimeUtc < File.GetLastWriteTimeUtc(sessionFile)) return null;
            var meta = JsonSerializer.Deserialize<SessionMeta>(await File.ReadAllBytesAsync(info.FullName, ct).ConfigureAwait(false));
            return meta is not null && string.Equals(meta.Id, id, StringComparison.Ordinal) ? meta : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    private async Task<Envelope?> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            var env = ParseEnvelope(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
            if (env?.Meta is null || env.Serialized is null || !IsValidId(env.Meta.Id)
                || !string.Equals(env.Meta.Id + ".json", Path.GetFileName(path), StringComparison.Ordinal))
                throw new JsonException("Invalid session envelope.");
            return env;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or DecoderFallbackException)
        {
            _logger.LogWarning("Skipping corrupted session file {Path} ({Reason}).", path, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Reads either envelope form. "Session" (raw JSON value) is returned as the exact text that was stored; "Serialized" is the older escaped string.</summary>
    private static Envelope? ParseEnvelope(ReadOnlySpan<byte> utf8)
    {
        if (utf8.StartsWith(Encoding.UTF8.Preamble)) utf8 = utf8[Encoding.UTF8.Preamble.Length..];
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth + 1 });
        if (!reader.Read()) return null;
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Session envelope is not an object.");
        SessionMeta? meta = null;
        string? serialized = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("Meta"u8))
            {
                reader.Read();
                meta = JsonSerializer.Deserialize<SessionMeta>(ref reader);
            }
            else if (reader.ValueTextEquals("Session"u8))
            {
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                serialized = StrictUtf8.GetString(utf8[start..(int)reader.BytesConsumed]);
            }
            else if (reader.ValueTextEquals("Serialized"u8))
            {
                reader.Read();
                serialized = reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString(),
                    JsonTokenType.Null => null,
                    _ => throw new JsonException("Serialized must be a string."),
                };
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw new JsonException("Unexpected content after the session envelope.");
        return meta is null || serialized is null ? null : new Envelope(meta, serialized);
    }
}
