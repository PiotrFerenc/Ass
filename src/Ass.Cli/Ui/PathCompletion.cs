namespace Ass.Cli.Ui;

/// <summary>
/// Candidates for "@path" in the input line. The list of workspace files is walked in the background and kept, so asking for candidates
/// never waits for the disk; when the list is older than <see cref="MaxAge"/> it is answered from and walked again for the next question.
/// </summary>
/// <param name="enumerate">Workspace-relative file paths with '/' separators, ignored files already left out.</param>
public sealed class PathCompletion(Func<CancellationToken, IEnumerable<string>> enumerate)
{
    /// <summary>Files taken from the walk; a larger workspace is only completed partly.</summary>
    internal const int MaxFiles = 50_000;
    internal const int MaxCandidates = 50;
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxWalk = TimeSpan.FromSeconds(20);

    private readonly object _lock = new();
    private volatile string[]? _paths;
    private long _builtAt;
    private Task? _build;

    /// <summary>Starts a walk unless one is running or the list is recent. The returned task (never failing) is for tests.</summary>
    public Task Refresh()
    {
        lock (_lock)
        {
            if (_build is { IsCompleted: false } running) return running;
            if (_paths is not null && TimeSpan.FromMilliseconds(Environment.TickCount64 - _builtAt) < MaxAge) return Task.CompletedTask;
            return _build = Task.Run(Build);
        }
    }

    private void Build()
    {
        var files = new List<string>();
        var directories = new HashSet<string>(StringComparer.Ordinal);
        using var limit = new CancellationTokenSource(MaxWalk);
        try
        {
            foreach (var file in enumerate(limit.Token))
            {
                if (file.Any(char.IsControl)) continue;   // would reach the terminal as an escape sequence
                files.Add(file);
                for (var slash = file.LastIndexOf('/'); slash > 0 && directories.Add(file[..(slash + 1)]); slash = file.LastIndexOf('/', slash - 1)) { }
                if (files.Count >= MaxFiles) break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException) { }   // what was found so far is still useful
        _paths = [.. directories, .. files];
        lock (_lock) _builtAt = Environment.TickCount64;
    }

    /// <summary>
    /// The best matches for the text typed after "@", or null while the first walk is still running. The values are what replaces the
    /// typed "@text": "@relative/path ", quoted when the path contains white space.
    /// </summary>
    public IReadOnlyList<CompletionItem>? Complete(string partial)
    {
        _ = Refresh();
        if (_paths is not { } paths) return null;
        var query = partial.TrimStart('"').Replace('\\', '/');
        if (query.StartsWith("./", StringComparison.Ordinal)) query = query[2..];
        return paths
            .Select(p => (Path: p, Rank: Rank(p, query)))
            .Where(m => m.Rank >= 0)
            .OrderBy(m => m.Rank).ThenBy(m => m.Path.Length).ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
            .Take(MaxCandidates)
            .Select(m => new CompletionItem(m.Path.Any(char.IsWhiteSpace) ? $"@\"{m.Path}\" " : $"@{m.Path} "))
            .ToList();
    }

    /// <summary>Lower is better, -1 is no match: whole path, whole name, start of the name, start of another segment, inside the name, inside the path.</summary>
    internal static int Rank(string path, string query)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        var trimmed = path.AsSpan().TrimEnd('/');
        var nameStart = trimmed.LastIndexOf('/') + 1;
        if (query.Length == 0) return trimmed.Count('/');   // nothing typed yet: the top of the tree first
        if (path.Equals(query, ignoreCase) || trimmed.Equals(query, ignoreCase)) return 0;
        var name = trimmed[nameStart..];
        if (name.Equals(query, ignoreCase)) return 1;
        if (name.StartsWith(query, ignoreCase)) return 2;
        var inside = -1;
        for (var at = path.IndexOf(query, ignoreCase); at >= 0; at = path.IndexOf(query, at + 1, ignoreCase))
        {
            if (at == 0 || path[at - 1] == '/') return 3;
            inside = at;
        }
        return inside < 0 ? -1 : inside >= nameStart ? 4 : 5;
    }
}
