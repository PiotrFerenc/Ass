using System.Text;
using Ass.Application.Abstractions;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Persistence;

internal sealed class ProjectMemory(IWorkspaceRoot root) : IProjectMemory, IProjectMemoryStore
{
    internal const int MaxBytes = 64 * 1024;
    internal const string TruncationMarker = "\n\n[... project memory truncated ...]";
    private static readonly string MemoryRel = Path.Combine(".ass", "MEMORY.md");
    private static readonly string RulesRel = Path.Combine(".ass", "rules");

    public string MemoryFilePath => ".ass/MEMORY.md";

    public async Task<string?> LoadAsync(CancellationToken ct)
    {
        var (_, text) = await GatherAsync(ct).ConfigureAwait(false);
        return text;
    }

    public async Task<IReadOnlyList<string>> ListSourcesAsync(CancellationToken ct)
    {
        var (sources, _) = await GatherAsync(ct).ConfigureAwait(false);
        return sources;
    }

    public Task<Result<string>> EnsureFileAsync(CancellationToken ct)
    {
        var path = ResolveMemoryFile();
        if (path.IsFailure) return Task.FromResult(path);
        try
        {
            if (!File.Exists(path.Value))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path.Value)!);
                File.WriteAllText(path.Value, "");
            }
            return Task.FromResult(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(Result<string>.Fail("memory.write_failed", ex.Message));
        }
    }

    public async Task<Result> AppendAsync(string text, CancellationToken ct)
    {
        var line = string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();
        if (line.Length == 0) return Result.Fail(Error.Of("memory.empty", "Nothing to add."));
        if (line.Contains('\0')) return Result.Fail(Error.Of("memory.invalid", "Text contains a NUL character."));
        var path = ResolveMemoryFile();
        if (path.IsFailure) return Result.Fail(path.Error!);
        try
        {
            var dir = Path.GetDirectoryName(path.Value)!;
            Directory.CreateDirectory(dir);
            var existing = File.Exists(path.Value) ? await File.ReadAllTextAsync(path.Value, ct).ConfigureAwait(false) : "";
            var sb = new StringBuilder(existing);
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            sb.Append("- ").Append(line).Append('\n');
            var tmp = Path.Combine(dir, $".MEMORY.md.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(tmp, sb.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
                File.Move(tmp, path.Value, overwrite: true);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
            return Result.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result.Fail(Error.Of("memory.write_failed", ex.Message));
        }
    }

    private Result<string> ResolveMemoryFile()
    {
        // Both the directory and an existing file must resolve inside the workspace (a symlinked .ass or MEMORY.md must not escape).
        var abs = Path.Combine(root.RootPath, MemoryRel);
        try { Directory.CreateDirectory(Path.GetDirectoryName(abs)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<string>.Fail("memory.write_failed", ex.Message); }
        var dir = root.Resolve(".ass");
        if (dir.IsFailure) return Result<string>.Fail(dir.Error!);
        if (!File.Exists(abs) && !(new FileInfo(abs).LinkTarget is not null)) return Path.Combine(dir.Value, "MEMORY.md");
        return root.Resolve(MemoryRel);
    }

    private async Task<(IReadOnlyList<string> Sources, string? Text)> GatherAsync(CancellationToken ct)
    {
        var sources = new List<string>();
        var parts = new List<string>();
        var total = 0;

        string[] candidates = [MemoryRel, "ASS.md", "CLAUDE.md"];
        foreach (var rel in candidates)
        {
            var text = await TryReadAsync(rel, ct).ConfigureAwait(false);
            if (text is null) continue;
            sources.Add(rel.Replace('\\', '/'));
            parts.Add(text);
            total += Encoding.UTF8.GetByteCount(text);
            break;
        }

        foreach (var rel in RuleFiles())
        {
            if (total > MaxBytes) break;
            var text = await TryReadAsync(rel, ct).ConfigureAwait(false);
            if (text is null) continue;
            var name = rel[(RulesRel.Length + 1)..].Replace('\\', '/');
            sources.Add(rel.Replace('\\', '/'));
            var part = $"## rule: {name}\n\n{text}";
            parts.Add(part);
            total += Encoding.UTF8.GetByteCount(part);
        }

        if (parts.Count == 0) return (sources, null);
        var joined = string.Join("\n\n", parts);
        var bytes = Encoding.UTF8.GetBytes(joined);
        if (bytes.Length <= MaxBytes) return (sources, joined);
        return (sources, Encoding.UTF8.GetString(bytes, 0, MaxBytes).TrimEnd('�') + TruncationMarker);
    }

    private IEnumerable<string> RuleFiles()
    {
        var dirAbs = Path.Combine(root.RootPath, RulesRel);
        if (!Directory.Exists(dirAbs)) yield break;
        // a symlinked .ass or .ass/rules pointing outside the workspace contributes nothing
        if (root.Resolve(".ass").IsFailure || root.Resolve(RulesRel).IsFailure) yield break;
        string[] files;
        try { files = Directory.GetFiles(dirAbs, "*.md", SearchOption.AllDirectories); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        var rels = files.Select(f => Path.GetRelativePath(root.RootPath, f)).OrderBy(f => f.Replace('\\', '/'), StringComparer.Ordinal);
        foreach (var r in rels) yield return r;
    }

    /// <summary>Reads up to MaxBytes+1 bytes of a workspace file; null when missing, outside the workspace or blank.</summary>
    private async Task<string?> TryReadAsync(string rel, CancellationToken ct)
    {
        // Resolve canonicalises symlinks and fails outside the workspace (SEC-1): a CLAUDE.md that is a link
        // to ~/.ssh/id_rsa must never end up in the system prompt.
        if (!File.Exists(Path.Combine(root.RootPath, rel))) return null;
        var resolved = root.Resolve(rel);
        if (resolved.IsFailure) return null;
        var path = resolved.Value;
        if (!File.Exists(path)) return null;
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[MaxBytes + 1];
        var read = 0;
        while (read < buf.Length)
        {
            var n = await fs.ReadAsync(buf.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
        }
        var text = Encoding.UTF8.GetString(buf, 0, read).TrimEnd('�');
        return string.IsNullOrWhiteSpace(text) ? null : text;   // oversized files are cut by the combined cap in GatherAsync
    }
}
