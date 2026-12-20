using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;

namespace Ass.Infrastructure.Persistence;

/// <summary>A lesson together with the token sets used for keyword scoring, computed once (on first use) instead of on every search.</summary>
internal sealed class IndexedLesson
{
    private sealed class TokenSets(Lesson l)
    {
        public readonly HashSet<string> Tags = LessonStore.Tokens(string.Join(' ', l.Tags)).Select(LessonStore.Stem).ToHashSet(StringComparer.Ordinal);
        public readonly HashSet<string> Title = LessonStore.Tokens(l.Title).Select(LessonStore.Stem).ToHashSet(StringComparer.Ordinal);
        public readonly HashSet<string> Body = LessonStore.Tokens(l.Situation + " " + l.Rule).Select(LessonStore.Stem).ToHashSet(StringComparer.Ordinal);
        public readonly string Paths = LessonStore.Normalize(string.Join(' ', l.Paths));
    }

    private readonly Lazy<TokenSets> _tokens;

    public IndexedLesson(Lesson lesson)
    {
        Lesson = lesson;
        _tokens = new Lazy<TokenSets>(() => new TokenSets(lesson));
    }

    private IndexedLesson(Lesson lesson, Lazy<TokenSets> tokens)
    {
        Lesson = lesson;
        _tokens = tokens;
    }

    public Lesson Lesson { get; }

    /// <summary>The same index for a copy of the lesson that differs only in fields that are not scored (counters, dates, flags).</summary>
    public IndexedLesson WithCounters(Lesson sameText) => ReferenceEquals(sameText, Lesson) ? this : new IndexedLesson(sameText, _tokens);

    /// <summary>Keyword score for the (stemmed) query terms: tag 3, title 2, situation/rule 1, path 1.</summary>
    public int Score(IReadOnlyList<string> terms)
    {
        var t = _tokens.Value;
        var score = 0;
        foreach (var term in terms)
        {
            if (t.Tags.Contains(term)) score += 3;
            if (t.Title.Contains(term)) score += 2;
            if (t.Body.Contains(term)) score += 1;
            if (term.Length >= 4 && t.Paths.Contains(term, StringComparison.Ordinal)) score += 1;
        }
        return score;
    }
}

/// <summary>
/// Parsed lesson files of one directory, kept between calls. A file is read again only when its modification time or size changed,
/// when it was modified so recently that a same-size rewrite could share its timestamp, or after <see cref="Forget"/> (own writes).
/// </summary>
internal sealed class LessonFileCache(bool shared)
{
    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(2);

    private sealed record Entry(long ModifiedTicks, long Length, DateTime ReadAtUtc, IndexedLesson? Lesson);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Every valid lesson file directly in <paramref name="dir"/>, ordered by file name. Symlinked and oversized files are ignored.</summary>
    public async Task<IReadOnlyList<IndexedLesson>> LoadAllAsync(string dir, CancellationToken ct)
    {
        FileInfo[] files;
        try { files = new DirectoryInfo(dir).GetFiles("*.md", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        Array.Sort(files, static (a, b) => string.CompareOrdinal(a.FullName, b.FullName));

        var list = new List<IndexedLesson>(files.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            seen.Add(f.FullName);
            if (await LoadAsync(f, ct).ConfigureAwait(false) is { } l) list.Add(l);
        }
        // Entries of files that are gone (from this directory only: the cache key is the full path).
        var prefix = Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar;
        foreach (var key in _entries.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !seen.Contains(key)) _entries.TryRemove(key, out _);
        return list;
    }

    public Task<IndexedLesson?> LoadOneAsync(string dir, string id, CancellationToken ct) =>
        LessonStore.IsValidId(id) ? LoadAsync(new FileInfo(Path.Combine(dir, id + ".md")), ct) : Task.FromResult<IndexedLesson?>(null);

    /// <summary>Drops what is known about one lesson file, so the next load reads it whatever its timestamp says.</summary>
    public void Forget(string dir, string id) => _entries.TryRemove(Path.Combine(dir, id + ".md"), out _);

    private async Task<IndexedLesson?> LoadAsync(FileInfo info, CancellationToken ct)
    {
        var path = info.FullName;
        try
        {
            var id = Path.GetFileNameWithoutExtension(path);
            // Symlinked lesson files are ignored; so are names that are not lesson ids.
            if (!info.Exists || !LessonStore.IsValidId(id) || info.Length > LessonStore.MaxFileBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                _entries.TryRemove(path, out _);
                return null;
            }
            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;
            if (_entries.TryGetValue(path, out var e) && e.ModifiedTicks == ticks && e.Length == length && ticks < (e.ReadAtUtc - FreshWindow).Ticks)
                return e.Lesson;

            var readAt = DateTime.UtcNow;
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            // A "scope: shared" marker inside a repository file means nothing; a file in the shared directory is always shared.
            var lesson = LessonStore.Parse(id, text) is { } l ? new IndexedLesson(l with { Shared = shared }) : null;
            _entries[path] = new Entry(ticks, length, readAt, lesson);
            return lesson;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _entries.TryRemove(path, out _);
            return null;
        }
    }
}

/// <summary>Use counters of one lesson as recorded in the side file.</summary>
internal readonly record struct LessonUsage(int Hits, DateTimeOffset? LastUsed);

/// <summary>
/// Use counters (hits, last_used) of the repository's lessons in one file, <c>.ass/state/lesson-usage.json</c>, so that recalling a lesson
/// no longer rewrites a lesson file that is meant to be versioned. The directory ignores itself (its own .gitignore holds "*") and is also
/// listed in .git/info/exclude by the git infrastructure, so nothing in it is ever tracked or checkpointed.
/// <para>
/// This file is the source of truth for the counters of every lesson it mentions. A lesson it does not mention keeps the values written in
/// its own file (lessons saved by earlier versions).
/// </para>
/// Format: <c>{"version":1,"lessons":{"&lt;id&gt;":{"hits":3,"last_used":"2026-01-02T03:04:05.0000000+00:00"}}}</c>.
/// Callers serialise writes (the lesson store's gate).
/// </summary>
internal sealed class LessonUsageFile(IWorkspaceRoot root)
{
    internal const string RelativeDirectory = ".ass/state";
    internal const string FileName = "lesson-usage.json";
    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(2);
    private static readonly IReadOnlyDictionary<string, LessonUsage> Empty = new Dictionary<string, LessonUsage>();

    private sealed record Snapshot(string Path, long ModifiedTicks, long Length, DateTime ReadAtUtc, IReadOnlyDictionary<string, LessonUsage> Usage);

    private Snapshot? _snapshot;

    /// <summary>The recorded counters by lesson id (empty when there is no readable file). Cached by modification time and size.</summary>
    public async Task<IReadOnlyDictionary<string, LessonUsage>> ReadAsync(CancellationToken ct)
    {
        var dir = Directory_(create: false);
        if (dir is null) return Empty;
        var path = Path.Combine(dir, FileName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return Empty;
            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;
            var s = _snapshot;
            if (s is not null && s.Path == path && s.ModifiedTicks == ticks && s.Length == length && ticks < (s.ReadAtUtc - FreshWindow).Ticks)
                return s.Usage;
            var readAt = DateTime.UtcNow;
            var usage = Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            _snapshot = new Snapshot(path, ticks, length, readAt, usage);
            return usage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Empty; }
    }

    /// <summary>
    /// Reads the counters, lets <paramref name="change"/> edit them and, when it returns true, writes the file once (temp file + move).
    /// Best effort: returns false when nothing was written (no change, or the directory cannot be used).
    /// </summary>
    public async Task<bool> UpdateAsync(Func<Dictionary<string, LessonUsage>, bool> change, CancellationToken ct)
    {
        var usage = new Dictionary<string, LessonUsage>(await ReadAsync(ct).ConfigureAwait(false), StringComparer.Ordinal);
        if (!change(usage)) return false;
        var dir = Directory_(create: true);
        if (dir is null) return false;
        var path = Path.Combine(dir, FileName);
        var tmp = Path.Combine(dir, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return false;   // never write through a symlink
            await File.WriteAllTextAsync(tmp, Serialize(usage), new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            _snapshot = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
    }

    /// <summary>The state directory when it resolves inside the workspace (a symlink that leaves it is not used); optionally created, self-ignoring.</summary>
    private string? Directory_(bool create)
    {
        var abs = Path.Combine(root.RootPath, ".ass", "state");
        try
        {
            if (!Directory.Exists(abs))
            {
                if (!create) return null;
                Directory.CreateDirectory(abs);
            }
            if (root.Resolve(".ass").IsFailure) return null;
            var r = root.Resolve(RelativeDirectory);
            if (r.IsFailure) return null;
            if (create)
            {
                var ignore = Path.Combine(r.Value, ".gitignore");
                if (!File.Exists(ignore)) File.WriteAllText(ignore, "# Per-machine agent state: never committed.\n*\n");
            }
            return r.Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Serialize(IReadOnlyDictionary<string, LessonUsage> usage)
    {
        var lessons = new JsonObject();
        foreach (var (id, u) in usage.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            lessons[id] = new JsonObject
            {
                ["hits"] = u.Hits,
                ["last_used"] = u.LastUsed?.ToString("O", CultureInfo.InvariantCulture),
            };
        return new JsonObject { ["version"] = 1, ["lessons"] = lessons }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Tolerant: anything unreadable counts as "no entry", so the lesson file's own values apply.</summary>
    internal static IReadOnlyDictionary<string, LessonUsage> Parse(string text)
    {
        var result = new Dictionary<string, LessonUsage>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("lessons", out var lessons) || lessons.ValueKind != JsonValueKind.Object)
                return result;
            foreach (var p in lessons.EnumerateObject())
            {
                if (!LessonStore.IsValidId(p.Name) || p.Value.ValueKind != JsonValueKind.Object) continue;
                var hits = p.Value.TryGetProperty("hits", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var n) ? Math.Max(0, n) : 0;
                DateTimeOffset? last = p.Value.TryGetProperty("last_used", out var d) && d.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(d.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when) ? when : null;
                result[p.Name] = new LessonUsage(hits, last);
            }
        }
        catch (JsonException) { }
        return result;
    }
}
