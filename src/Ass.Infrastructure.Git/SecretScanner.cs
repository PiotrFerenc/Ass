using System.Text.RegularExpressions;

namespace Ass.Infrastructure.Git;

/// <summary>Heuristic detection of files that likely contain secrets (kept out of the baseline commit).</summary>
internal static partial class SecretScanner
{
    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", ".netrc", ".npmrc", ".pgpass", ".git-credentials",
        "credentials.json", "secrets.json", "service-account.json", "terraform.tfvars",
    };
    private static readonly HashSet<string> SecretExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".pfx", ".p12", ".jks", ".keystore", ".ppk",
    };
    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".config", ".yml", ".yaml", ".xml", ".ini", ".properties", ".toml", ".env", ".txt", ".cfg",
    };
    private static readonly string[] TemplateSuffixes = [".example", ".sample", ".template", ".dist"];
    private const long MaxScanBytes = 256 * 1024;

    public static bool IsSecretByName(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        if (SecretNames.Contains(name) || SecretExtensions.Contains(Path.GetExtension(name))) return true;
        if (name.Equals(".env", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
            return !TemplateSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        return false;
    }

    public static bool IsSecretByContent(string fullPath)
    {
        try
        {
            if (!ScannedExtensions.Contains(Path.GetExtension(fullPath))) return false;
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxScanBytes) return false;
            if (info.LinkTarget is not null) return false;
            var bytes = File.ReadAllBytes(fullPath);
            if (Array.IndexOf(bytes, (byte)0) >= 0) return false;
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            return PrivateKeyHeader().IsMatch(text) || SecretAssignment().IsMatch(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex("-----BEGIN [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyHeader();

    [GeneratedRegex("""["']?(api[_-]?key|secret|client[_-]?secret|password|pwd|access[_-]?key|auth[_-]?token|token)["']?\s*[:=]\s*["']?(?!null\b|true\b|false\b|<|\$\{|%)[^\s"',;<>{}]{6,}""", RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignment();
}
