using System.Security.Cryptography;
using System.Text;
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
    /// <summary>Stored in appsettings.json beside the program (outside any repository), section Ass:TrustedSkillSets. Never read from the project's .ass/.</summary>
    public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => settings.IsTrustedAsync(key, ct);

    public Task TrustAsync(string key, CancellationToken ct) => settings.AddTrustedSkillSetAsync(key, ct);
}
