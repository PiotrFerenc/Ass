namespace Ass.Infrastructure.Git;

/// <summary>One record of <c>git worktree list --porcelain</c>, before Ass decides whether it manages the worktree.</summary>
internal sealed record WorktreeEntry(string Path, string? Head, string? Branch, bool Bare, bool Locked, bool Prunable);

/// <summary>
/// Parser of <c>git worktree list --porcelain</c>: records separated by an empty line, one attribute per line
/// ("worktree &lt;path&gt;", "HEAD &lt;sha&gt;", "branch refs/heads/&lt;name&gt;" or "detached" or "bare", optionally "locked [reason]" and
/// "prunable [reason]"). The first record is always the main worktree.
/// </summary>
internal static class WorktreeParser
{
    private const string Heads = "refs/heads/";

    public static List<WorktreeEntry> Parse(string porcelain)
    {
        var result = new List<WorktreeEntry>();
        string? path = null, head = null, branch = null;
        bool bare = false, locked = false, prunable = false;

        void Flush()
        {
            if (path is not null) result.Add(new WorktreeEntry(path, head, branch, bare, locked, prunable));
            path = head = branch = null;
            bare = locked = prunable = false;
        }

        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) { Flush(); continue; }
            var space = line.IndexOf(' ');
            var key = space < 0 ? line : line[..space];
            var value = space < 0 ? "" : line[(space + 1)..];
            switch (key)
            {
                case "worktree": Flush(); path = value; break;
                case "HEAD": head = value; break;
                case "branch": branch = value.StartsWith(Heads, StringComparison.Ordinal) ? value[Heads.Length..] : value; break;
                case "bare": bare = true; break;
                case "locked": locked = true; break;
                case "prunable": prunable = true; break;
            }
        }
        Flush();
        return result;
    }
}
