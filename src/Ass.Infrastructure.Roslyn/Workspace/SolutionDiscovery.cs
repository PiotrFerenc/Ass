namespace Ass.Infrastructure.Roslyn.Workspace;

internal static class SolutionDiscovery
{
    private const int MaxDepth = 3;
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules", ".git", ".vs", ".ass", ".idea" };

    /// <summary>
    /// Deterministic choice: .slnx before .sln, shallowest first, then ordinal path.
    /// Returns all candidates (best first) so that callers can log the ambiguity.
    /// </summary>
    public static IReadOnlyList<string> Find(string rootPath)
    {
        var found = new List<(string Path, int Depth)>();
        Walk(rootPath, 0, found);
        return found
            .OrderBy(f => f.Depth)
            .ThenBy(f => f.Path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => f.Path)
            .ToList();
    }

    private static void Walk(string dir, int depth, List<(string, int)> found)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var ext = Path.GetExtension(f);
                if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add((f, depth));
                }
            }
            if (depth >= MaxDepth || (depth == 0 && found.Count > 0))
            {
                return;
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(d);
                if (Skipped.Contains(name) || (new DirectoryInfo(d).Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
                Walk(d, depth + 1, found);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // unreadable directory: skip
        }
    }
}
