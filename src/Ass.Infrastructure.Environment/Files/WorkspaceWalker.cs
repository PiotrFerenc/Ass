namespace Ass.Infrastructure.Environment;

/// <summary>Enumerates workspace files honouring .gitignore (nested + .git/info/exclude) and built-in ignores. Does not follow symlinks.</summary>
internal static class WorkspaceWalker
{
    private static readonly HashSet<string> AlwaysIgnoredDirs = new(StringComparer.Ordinal) { ".git", "bin", "obj" };

    /// <summary>Yields root-relative '/' separated file paths.</summary>
    /// <param name="directoryPrefix">
    /// Directory names every wanted file lies under (see <see cref="GlobPattern.LiteralDirectoryPrefix"/>). Only that subtree is walked, but the
    /// directories leading to it are still checked against the ignore rules, so the result is the full walk filtered to the subtree.
    /// </param>
    /// <param name="prefixIgnoreCase">Compare <paramref name="directoryPrefix"/> names ignoring case (as the glob does on Windows).</param>
    public static IEnumerable<string> EnumerateFiles(string root, CancellationToken ct, int maxFiles = 200_000,
        IReadOnlyList<string>? directoryPrefix = null, bool prefixIgnoreCase = false)
    {
        var count = 0;
        var prefix = directoryPrefix ?? [];
        var prefixComparison = prefixIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var exclude = GitIgnoreCache.Get(Path.Combine(root, ".git", "info", "exclude"));
        var stack = new Stack<(string Abs, string Rel, int Depth, List<(string Base, GitIgnore Ignore)> Ignores)>();
        var rootIgnores = new List<(string, GitIgnore)>();
        if (exclude is not null) rootIgnores.Add(("", exclude));
        stack.Push((root, "", 0, rootIgnores));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (abs, rel, depth, parentIgnores) = stack.Pop();

            List<FileSystemInfo> entries;
            try { entries = [.. new DirectoryInfo(abs).EnumerateFileSystemInfos()]; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            var ignores = parentIgnores;
            if (!entries.Exists(e => e.Name == ".gitignore")) GitIgnoreCache.Forget(abs, ".gitignore");
            else if (GitIgnoreCache.Get(Path.Combine(abs, ".gitignore")) is { } local) ignores = [.. parentIgnores, (rel, local)];

            // Above the wanted subtree only the one directory leading to it matters.
            var wanted = depth < prefix.Count ? prefix[depth] : null;
            if (wanted is not null) entries.RemoveAll(e => !e.Name.Equals(wanted, prefixComparison));
            entries.Sort(static (x, y) => StringComparer.Ordinal.Compare(x.Name, y.Name));

            var subdirs = new List<(string, string)>();
            foreach (var e in entries)
            {
                var attributes = e.Attributes;
                // Never follow symlinks. Only reparse points can be links, so the (costlier) target lookup is limited to them.
                if (attributes.HasFlag(FileAttributes.ReparsePoint) && e.LinkTarget is not null) continue;
                var isDir = attributes.HasFlag(FileAttributes.Directory);
                if (wanted is not null && !isDir) continue;
                var childRel = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (isDir && AlwaysIgnoredDirs.Contains(e.Name)) continue;
                if (IsIgnored(ignores, childRel, isDir)) continue;
                if (isDir) subdirs.Add((e.FullName, childRel));
                else { if (++count > maxFiles) yield break; yield return childRel; }
            }
            for (var i = subdirs.Count - 1; i >= 0; i--) stack.Push((subdirs[i].Item1, subdirs[i].Item2, depth + 1, ignores));
        }
    }

    /// <summary>
    /// Tells for the direct entries (name, is directory) of one directory whether <see cref="EnumerateFiles"/> would leave them out, without walking
    /// anything. Links are judged by the ignore rules alone.
    /// </summary>
    public static Func<string, bool, bool> IgnoreCheck(string root, string relDirectory)
    {
        var ignores = new List<(string Base, GitIgnore Ignore)>();
        if (GitIgnoreCache.Get(Path.Combine(root, ".git", "info", "exclude")) is { } exclude) ignores.Add(("", exclude));
        bool Ignored(string rel, string name, bool isDir) => (isDir && AlwaysIgnoredDirs.Contains(name)) || IsIgnored(ignores, rel, isDir);
        void Load(string rel) { if (GitIgnoreCache.Get(Path.Combine(root, rel, ".gitignore")) is { } local) ignores.Add((rel, local)); }

        Load("");
        var current = "";
        foreach (var name in relDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? name : current + "/" + name;
            if (Ignored(current, name, true)) return (_, _) => true;
            Load(current);
        }
        return (name, isDir) => Ignored(current.Length == 0 ? name : current + "/" + name, name, isDir);
    }

    private static bool IsIgnored(List<(string Base, GitIgnore Ignore)> ignores, string rel, bool isDir)
    {
        bool? result = null;
        foreach (var (b, ig) in ignores)
        {
            var m = ig.Match(b.Length == 0 ? rel : rel.AsSpan(b.Length + 1), isDir);
            if (m.HasValue) result = m;
        }
        return result == true;
    }
}
