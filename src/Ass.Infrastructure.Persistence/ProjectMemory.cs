using System.Text;
using Ass.Application.Abstractions;

namespace Ass.Infrastructure.Persistence;

internal sealed class ProjectMemory(IWorkspaceRoot root) : IProjectMemory
{
    internal const int MaxBytes = 64 * 1024;
    internal const string TruncationMarker = "\n\n[... project memory truncated ...]";

    public async Task<string?> LoadAsync(CancellationToken ct)
    {
        string[] candidates = [Path.Combine(".ass", "MEMORY.md"), "ASS.md", "CLAUDE.md"];
        foreach (var rel in candidates)
        {
            var path = Path.Combine(root.RootPath, rel);
            if (!File.Exists(path)) continue;
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buf = new byte[MaxBytes + 1];
            var read = 0;
            while (read < buf.Length)
            {
                var n = await fs.ReadAsync(buf.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            var truncated = read > MaxBytes;
            var text = Encoding.UTF8.GetString(buf, 0, Math.Min(read, MaxBytes)).TrimEnd('�');
            if (string.IsNullOrWhiteSpace(text)) continue;
            return truncated ? text + TruncationMarker : text;
        }
        return null;
    }
}
