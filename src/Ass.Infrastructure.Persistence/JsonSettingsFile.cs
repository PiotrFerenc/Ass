using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence;

/// <summary>
/// Tolerant JSON-object file with atomic updates. When the file cannot be written (read-only install) the updated document is kept
/// in memory for the current process and a single warning is emitted.
/// </summary>
internal sealed class JsonSettingsFile(string path, ILogger logger, Action<string>? warn)
{
    // One writer at a time for the whole process (several instances may point at the same file).
    private static readonly SemaphoreSlim Gate = new(1, 1);
    internal static readonly JsonDocumentOptions DocOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    internal static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private JsonObject? _memory; // set only while the file is not writable
    private bool _warned;
    private bool _corrupt;       // the file was not valid JSON when a save was attempted; it is left alone for the rest of the run
    private int _version;        // bumped by every update made through this instance

    public string Path => path;

    /// <summary>What the file looked like at one moment: enough to tell, without reading it, whether a later read could give something else.</summary>
    internal readonly record struct Stamp(bool Exists, long ModifiedTicks, long Length, int Version)
    {
        /// <summary>
        /// True when the file was modified so close to <paramref name="readAtUtc"/> that another write of the same size could carry the
        /// same timestamp on a file system with coarse timestamps. Such a stamp must not be used to skip a read.
        /// </summary>
        public bool IsTooFreshToTrust(DateTime readAtUtc) => Exists && ModifiedTicks >= readAtUtc.Ticks - TimeSpan.FromSeconds(2).Ticks;
    }

    /// <summary>Current stamp of the file (one stat call, no read). Take it before <see cref="ReadAsync"/>, never after.</summary>
    public Stamp GetStamp()
    {
        var version = Volatile.Read(ref _version);
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new Stamp(true, info.LastWriteTimeUtc.Ticks, info.Length, version) : new Stamp(false, 0, 0, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new Stamp(false, -1, -1, version); }
    }

    /// <summary>Reads the file (or the in-memory document if writes failed). Missing => empty object. Corrupt => null (with warning).</summary>
    public async Task<JsonObject?> ReadAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await ReadCoreAsync(ct).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    private async Task<JsonObject?> ReadCoreAsync(CancellationToken ct)
    {
        if (_memory is not null) return (JsonObject)_memory.DeepClone();
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            var node = JsonNode.Parse(text, documentOptions: DocOptions);
            if (node is JsonObject o) return o;
            logger.LogWarning("Settings file {Path} is not a JSON object; ignoring it.", path);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Settings file {Path} could not be read ({Reason}); ignoring it.", path, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Applies <paramref name="mutate"/> and persists atomically. Returns false when only the in-memory copy was updated.</summary>
    public async Task<bool> UpdateAsync(Func<JsonObject, JsonObject> mutate, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadCoreAsync(ct).ConfigureAwait(false);
            if (current is null)
            {
                // A corrupt file is never overwritten (the user may still want what is in it), and a save must not fail the command
                // that asked for it (/model, declining git init, trusting skills): like a read-only file, the change lives in memory.
                _memory = mutate(new JsonObject());
                _corrupt = true;
                Interlocked.Increment(ref _version);
                logger.LogWarning("Settings file {Path} is corrupt; changes are kept in memory for this run only.", path);
                WarnOnce($"Cannot save to {path} (the file is not valid JSON; fix or remove it); the change is kept for this run only.");
                return false;
            }
            var updated = mutate(current);
            Interlocked.Increment(ref _version);
            // Later saves of the same run stay in memory too: writing now would replace the corrupt file after all.
            if (_corrupt) { _memory = updated; return false; }
            try
            {
                await WriteAtomicAsync(updated, ct).ConfigureAwait(false);
                _memory = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _memory = updated;
                logger.LogWarning("Settings file {Path} is not writable ({Reason}); changes are kept in memory for this run only.", path, ex.GetType().Name);
                WarnOnce($"Cannot write {path} ({Reason(ex)}); the change is kept for this run only.");
                return false;
            }
        }
        finally { Gate.Release(); }
    }

    private void WarnOnce(string message)
    {
        if (_warned) return;
        _warned = true;
        warn?.Invoke(message);
    }

    private static string Reason(Exception ex) => ex is UnauthorizedAccessException ? "access denied or read-only" : ex.GetType().Name;

    /// <summary>Temp file in the same directory + move. An existing file's Unix mode is kept as is (restrictive stays restrictive, shared stays shared).</summary>
    private async Task WriteAtomicAsync(JsonObject updated, CancellationToken ct)
    {
        var dir = System.IO.Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, $".{System.IO.Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            // The temp copy may hold ApiKey/Headers, so it is created with its final mode from the start (never
            // world-readable for a moment): the existing file's mode, or owner-only for a new file.
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = File.Exists(path) ? File.GetUnixFileMode(path) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(tmp, options))
            await using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                await w.WriteAsync(updated.ToJsonString(WriteOptions).AsMemory(), ct).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows() && File.Exists(path))
                File.SetUnixFileMode(tmp, File.GetUnixFileMode(path)); // umask may have cleared bits
            File.Move(tmp, path, overwrite: true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
