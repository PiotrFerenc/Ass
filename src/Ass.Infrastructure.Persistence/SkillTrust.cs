using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Ass.Application.Abstractions;

namespace Ass.Infrastructure.Persistence;

/// <summary>Deterministic content hash of a skill directory (names + contents, no timestamps).</summary>
public static class SkillSetHasher
{
    public static string Compute(string directory)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (Directory.Exists(directory))
        {
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(f => (Full: f, Rel: Path.GetRelativePath(directory, f).Replace('\\', '/')))
                .OrderBy(x => x.Rel, StringComparer.Ordinal);
            foreach (var (full, rel) in files)
            {
                var content = File.ReadAllBytes(full);
                sha.AppendData(Encoding.UTF8.GetBytes(rel));
                sha.AppendData([0]);
                sha.AppendData(BitConverter.GetBytes((long)content.Length));
                sha.AppendData(content);
            }
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}

internal sealed class SkillTrustStore(SettingsProvider settings) : ISkillTrustStore
{
    private const string Key = "TrustedSkillSets";

    public async Task<bool> IsTrustedAsync(string key, CancellationToken ct)
    {
        var o = await settings.UserFile.ReadAsync(ct).ConfigureAwait(false);
        return o is not null && Find(o) is JsonArray arr && arr.Any(n => n?.GetValue<string>() == key);
    }

    public Task TrustAsync(string key, CancellationToken ct) =>
        settings.UserFile.UpdateAsync(o =>
        {
            var name = o.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, Key, StringComparison.OrdinalIgnoreCase)) ?? Key;
            var arr = o[name] as JsonArray ?? new JsonArray();
            if (!arr.Any(n => n?.GetValue<string>() == key)) arr.Add(key);
            o[name] = arr;
            return o;
        }, ct);

    private static JsonNode? Find(JsonObject o) =>
        o.FirstOrDefault(kv => string.Equals(kv.Key, Key, StringComparison.OrdinalIgnoreCase)).Value;
}
