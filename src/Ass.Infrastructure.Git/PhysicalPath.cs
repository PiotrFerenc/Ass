namespace Ass.Infrastructure.Git;

/// <summary>
/// Physical form of a path, resolved the way the workspace root resolves paths: every existing component is followed through symbolic
/// links (also in parents), '..' is applied after that, and the part that does not exist yet is appended as written. Nothing is cached:
/// a link can be created or retargeted at any moment.
/// </summary>
internal static class PhysicalPath
{
    private const int MaxLinkHops = 40;

    public static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The resolved absolute path, or null when it cannot be resolved (not rooted, a link loop, an unreadable link).</summary>
    public static string? Resolve(string path)
    {
        var current = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(current)) return null;
        var pending = new Stack<string>();
        Push(pending, path[current.Length..]);
        var hops = 0;
        var missing = false;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } parent ? parent : Path.GetPathRoot(current)!;
                continue;
            }
            var next = Path.Join(current, part);
            string? target = null;
            if (!missing)
            {
                try
                {
                    var info = new FileInfo(next);
                    target = info.LinkTarget;
                    if (target is null && !Exists(next)) missing = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            }
            if (target is null) { current = next; continue; }
            if (++hops > MaxLinkHops) return null;
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target)!;
                Push(pending, target[current.Length..]);
            }
            else Push(pending, target);
        }
        return current == Path.GetPathRoot(current) ? current : current.TrimEnd(Path.DirectorySeparatorChar);
    }

    /// <summary>True when anything is at the path: a file, a directory, or a link (also one that points nowhere).</summary>
    public static bool Exists(string path)
    {
        if (Directory.Exists(path) || File.Exists(path)) return true;
        try { return new FileInfo(path).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; } // cannot tell: treat as taken
    }

    public static bool Same(string a, string b) => string.Equals(a, b, Comparison);

    /// <summary>True when <paramref name="path"/> is <paramref name="directory"/> or lies anywhere below it (both already resolved).</summary>
    public static bool IsInsideOrSame(string path, string directory)
    {
        if (Same(path, directory)) return true;
        var prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, Comparison);
    }

    private static void Push(Stack<string> stack, string relative)
    {
        var parts = relative.Split(['/', Path.DirectorySeparatorChar]);
        for (var i = parts.Length - 1; i >= 0; i--) stack.Push(parts[i]);
    }
}
