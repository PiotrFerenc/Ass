namespace Ass.Infrastructure.Git;

/// <summary>
/// Keeps the agent's own state (session transcripts and file memory under .ass/) out of commits and checkpoints by
/// listing it in the repository-local .git/info/exclude. Transcripts can contain anything the agent read, secrets included.
/// .ass/skills stays trackable.
/// </summary>
internal static class AssStateExclude
{
    private const string Header = "# ass: agent state (never commit)";
    private static readonly string[] Lines = ["**/.ass/sessions/", "**/.ass/memory/"];

    public static async Task EnsureAsync(GitCli git, CancellationToken ct)
    {
        try
        {
            var p = await git.RunAsync(ct, "rev-parse", "--git-path", "info/exclude");
            if (!p.Ok) return;
            var path = Path.GetFullPath(p.Stdout.Trim(), git.WorkingDirectory);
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
