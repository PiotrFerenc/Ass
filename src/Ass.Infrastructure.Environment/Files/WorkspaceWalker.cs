namespace Ass.Infrastructure.Environment;

/// <summary>Enumerates workspace files honouring .gitignore (nested + .git/info/exclude) and built-in ignores. Does not follow symlinks.</summary>
internal static class WorkspaceWalker
{
    private static readonly HashSet<string> AlwaysIgnoredDirs = new(StringComparer.Ordinal) { ".git", "bin", "obj" };

    /// <summary>Yields root-relative '/' separated file paths.</summary>
    public static IEnumerable<string> EnumerateFiles(string root, CancellationToken ct, int maxFiles = 200_000)
    {
        var count = 0;
        var exclude = GitIgnore.Load(Path.Combine(root, ".git", "info", "exclude"));
        var stack = new Stack<(string Abs, string Rel, List<(string Base, GitIgnore Ignore)> Ignores)>();
        var rootIgnores = new List<(string, GitIgnore)>();
        if (exclude is not null) rootIgnores.Add(("", exclude));
        stack.Push((root, "", rootIgnores));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (abs, rel, parentIgnores) = stack.Pop();
            var ignores = parentIgnores;
            var local = GitIgnore.Load(Path.Combine(abs, ".gitignore"));
            if (local is not null) { ignores = [.. parentIgnores, (rel, local)]; }

            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(abs).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            var subdirs = new List<(string, string)>();
            foreach (var e in entries)
            {
                if (e.LinkTarget is not null) continue; // never follow symlinks
                var isDir = e.Attributes.HasFlag(FileAttributes.Directory);
                var childRel = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (isDir && AlwaysIgnoredDirs.Contains(e.Name)) continue;
                if (IsIgnored(ignores, childRel, isDir)) continue;
                if (isDir) subdirs.Add((e.FullName, childRel));
                else { if (++count > maxFiles) yield break; yield return childRel; }
            }
            for (var i = subdirs.Count - 1; i >= 0; i--) stack.Push((subdirs[i].Item1, subdirs[i].Item2, ignores));
        }
    }

    private static bool IsIgnored(List<(string Base, GitIgnore Ignore)> ignores, string rel, bool isDir)
    {
        bool? result = null;
        foreach (var (b, ig) in ignores)
        {
            var sub = b.Length == 0 ? rel : rel[(b.Length + 1)..];
            var m = ig.Match(sub, isDir);
            if (m.HasValue) result = m;
        }
        return result == true;
    }
}
