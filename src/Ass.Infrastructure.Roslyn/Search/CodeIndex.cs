using System.Collections.Concurrent;
using Ass.Application.Abstractions;
using Ass.Application.Common;

namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>One indexed file as a search sees it. The project is the nearest directory with a .csproj, by its file name.</summary>
internal readonly record struct IndexedFile(string Path, string Project, FileIndex Index);

/// <summary>
/// The declarations of every C# file of the workspace, in memory. Nothing is read before the first search; from then on each search walks
/// the workspace and parses only files whose modification time or size changed, so edits by our tools, by a shell command or by the user
/// are all seen without anybody having to report them.
/// </summary>
internal sealed class CodeIndex(IWorkspaceFiles files, IWorkspaceRoot root)
{
    /// <summary>Bigger sources are data or generated.</summary>
    private const long MaxFileBytes = 2 * 1024 * 1024;
    /// <summary>A file modified this shortly before it was read may be rewritten with the same size and timestamp: it is parsed again next time.</summary>
    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(2);

    private sealed record Entry(long ModifiedTicks, long Length, DateTime ReadAtUtc, FileIndex Index);

    // Written file by file: when a refresh is cancelled, what it has parsed is valid by its own stamp and the next refresh goes on from there.
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TermTable Terms { get; } = new();

    /// <summary>Test hook: how many files were parsed so far.</summary>
    internal int ParsedFiles;

    /// <summary>Brings the index up to date with the disk and returns it as an immutable list, which later refreshes do not touch.</summary>
    public async Task<IReadOnlyList<IndexedFile>> RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(() => RefreshCoreAsync(ct), ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<IReadOnlyList<IndexedFile>> RefreshCoreAsync(CancellationToken ct)
    {
        var sources = new List<string>();
        var projects = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in files.Enumerate(ct))
        {
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) { if (!GeneratedCode.IsGenerated(path)) sources.Add(path); }
            else if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) projects.TryAdd(Directory(path), Path.GetFileNameWithoutExtension(path));
        }

        var indexer = new FileIndexer(Terms);
        var indexes = await Bounded.ComputeAsync(sources, Bounded.Files, (path, token) => Task.FromResult(Update(path, indexer, token)), ct).ConfigureAwait(false);

        var result = new List<IndexedFile>(sources.Count);
        for (var i = 0; i < sources.Count; i++)
            if (indexes[i] is { } index) result.Add(new IndexedFile(sources[i], ProjectOf(Directory(sources[i]), projects), index));
        if (_entries.Count > result.Count)
        {
            var present = sources.ToHashSet(StringComparer.Ordinal);
            foreach (var path in _entries.Keys) if (!present.Contains(path)) _entries.TryRemove(path, out _);
        }
        return result;
    }

    /// <summary>The index of the file as it is on disk now, parsed only when needed; null when it cannot be read or is too big.</summary>
    private FileIndex? Update(string path, FileIndexer indexer, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(Path.Combine(root.RootPath, path));
            if (!info.Exists || info.Length > MaxFileBytes) { _entries.TryRemove(path, out _); return null; }
            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;
            if (_entries.TryGetValue(path, out var e) && e.ModifiedTicks == ticks && e.Length == length && ticks < (e.ReadAtUtc - FreshWindow).Ticks) return e.Index;
            var readAt = DateTime.UtcNow;
            var index = indexer.Index(path, TextEncoding.DecodeForReading(File.ReadAllBytes(info.FullName)), ct);
            Interlocked.Increment(ref ParsedFiles);
            _entries[path] = new Entry(ticks, length, readAt, index);
            return index;
        }
        // Gone or locked since the walk: not in the index rather than in it with old content.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _entries.TryRemove(path, out _); return null; }
    }

    private static string Directory(string path) => path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : "";

    /// <summary>Remembers the answer for every directory on the way, so a project's files share one lookup.</summary>
    private static string ProjectOf(string directory, Dictionary<string, string> projects)
    {
        if (projects.TryGetValue(directory, out var known)) return known;
        return projects[directory] = directory.Length == 0 ? "(no project)" : ProjectOf(Directory(directory), projects);
    }
}
