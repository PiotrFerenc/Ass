namespace Ass.Infrastructure.Git;

/// <summary>
/// Keeps the agent's own state (session transcripts, file memory, per-machine state such as lesson usage counters under .ass/)
/// out of commits and checkpoints by listing it in the repository-local .git/info/exclude. Transcripts can contain anything the agent
/// read, secrets included. .ass/skills and .ass/lessons stay trackable.
/// </summary>
internal static class AssStateExclude
{
    private const string Header = "# ass: agent state (never commit)";
    // .ass/coverage/ is no longer written; it stays listed so that measurements left by an older version are never committed.
    private static readonly string[] Lines = ["**/.ass/sessions/", "**/.ass/memory/", "**/.ass/state/", "**/.ass/coverage/"];

    public static async Task EnsureAsync(GitCli git, CancellationToken ct)
    {
        try
        {
            // The path is cached by GitCli (no git process after the first call); the small file itself is re-checked every time,
            // so lines removed by hand come back.
            var path = await git.InfoExcludePathAsync(ct);
            if (path is null) return;
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            var present = existing.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet();
            var add = new List<string>();
            if (Lines.Any(l => !present.Contains(l)))
            {
                if (!present.Contains(Header)) add.Add(Header);
                add.AddRange(Lines.Where(l => !present.Contains(l)));
            }
            if (add.Count == 0) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var prefix = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "";
            File.AppendAllText(path, prefix + string.Join('\n', add) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a read-only .git/info must not break commits or checkpoints.
        }
    }
}
