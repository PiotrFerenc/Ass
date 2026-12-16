using Ass.Application.Models;

namespace Ass.Infrastructure.Git;

internal static class StatusParser
{
    /// <summary>
    /// Parses `git status --porcelain=v2 -z --branch`. Entry status is the two-letter XY code (space for unchanged,
    /// "??" for untracked); for renames/copies Path is the new path.
    /// </summary>
    public static GitStatus Parse(string output)
    {
        string? branch = null;
        var entries = new List<GitStatusEntry>();
        var tokens = output.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            if (t.Length == 0) continue;
            if (t.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                var head = t["# branch.head ".Length..];
                branch = head == "(detached)" ? null : head;
            }
            else if (t[0] == '1' && t.Length > 2)
            {
                var f = t.Split(' ', 9);
                if (f.Length == 9) entries.Add(new GitStatusEntry(f[8], Xy(f[1])));
            }
            else if (t[0] == '2' && t.Length > 2)
            {
                var f = t.Split(' ', 10);
                if (f.Length == 10) entries.Add(new GitStatusEntry(f[9], Xy(f[1])));
                i++; // skip original path
            }
            else if (t[0] == 'u' && t.Length > 2)
            {
                var f = t.Split(' ', 11);
                if (f.Length == 11) entries.Add(new GitStatusEntry(f[10], Xy(f[1])));
            }
            else if (t[0] == '?' && t.Length > 2) entries.Add(new GitStatusEntry(t[2..], "??"));
        }
        return new GitStatus(branch, entries);
    }

    private static string Xy(string xy) => xy.Replace('.', ' ');
}
