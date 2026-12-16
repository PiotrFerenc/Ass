using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence;

/// <summary>Tolerant JSON-object file with atomic single-key updates.</summary>
internal sealed class JsonSettingsFile(string path, bool restrictPermissions, ILogger logger)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    internal static readonly JsonDocumentOptions DocOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    internal static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public string Path => path;

    /// <summary>Reads the file. Missing => empty object. Corrupt => null (with warning).</summary>
    public async Task<JsonObject?> ReadAsync(CancellationToken ct)
    {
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

    public async Task UpdateAsync(Func<JsonObject, JsonObject> mutate, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Settings file '{path}' is corrupt; fix or remove it before saving.");
            var updated = mutate(current);
            var dir = System.IO.Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var tmp = System.IO.Path.Combine(dir, $".{System.IO.Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(tmp, updated.ToJsonString(WriteOptions), ct).ConfigureAwait(false);
                if (restrictPermissions && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(tmp, path, overwrite: true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        finally { Gate.Release(); }
    }
}
