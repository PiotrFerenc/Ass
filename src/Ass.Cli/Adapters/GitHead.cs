namespace Ass.Cli.Adapters;

/// <summary>
/// The checked-out branch, read from the files git keeps it in: a git process per refresh of the status bar would be far too expensive.
/// </summary>
internal static class GitHead
{
    /// <summary>
    /// Branch name, "@" and the short commit id when HEAD is detached, or null outside a repository (or when it cannot be read).
    /// <paramref name="directory"/> may be below the repository root. In a linked worktree and in a submodule ".git" is a file that
    /// names the directory with their own HEAD.
    /// </summary>
    public static string? Read(string directory)
    {
        try
        {
            for (var dir = new DirectoryInfo(directory); dir is not null; dir = dir.Parent)
            {
                var git = Path.Combine(dir.FullName, ".git");
                if (File.Exists(git))
                {
                    const string key = "gitdir:";
                    var link = FirstLine(git);
                    if (!link.StartsWith(key, StringComparison.Ordinal)) return null;
                    git = Path.Combine(dir.FullName, link[key.Length..].Trim());   // an absolute path replaces the first part
                }
                else if (!Directory.Exists(git)) continue;
                return Parse(FirstLine(Path.Combine(git, "HEAD")));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    private static string? Parse(string head)
    {
        const string reference = "ref:", heads = "refs/heads/";
        if (!head.StartsWith(reference, StringComparison.Ordinal)) return head.Length >= 40 && head.All(char.IsAsciiHexDigit) ? "@" + head[..7] : null;
        var name = head[reference.Length..].Trim();
        if (name.StartsWith(heads, StringComparison.Ordinal)) name = name[heads.Length..];
        return name.Length == 0 || name == ".invalid" ? null : name;   // ".invalid": the reftable format keeps the branch elsewhere
    }

    private static string FirstLine(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadLine()?.Trim() ?? "";
    }
}
