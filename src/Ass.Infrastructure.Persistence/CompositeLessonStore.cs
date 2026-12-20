using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Persistence;

/// <summary>
/// Read-only view of the lessons directory in Ass:SharedLessonsPath. Confined to that directory: the directory itself is resolved through symlinks once,
/// ids are slugs (no '..' or separators), a symlinked lesson file is ignored. Nothing is written except by <see cref="PublishAsync"/> (explicit /learn share).
/// </summary>
internal sealed class SharedLessonSource : ISharedLessons
{
    private readonly string? _dir;

    /// <param name="configuredPath">Value of Ass:SharedLessonsPath: absolute, or starting with '~'. Anything else (blank, relative) means "not configured".</param>
    public SharedLessonSource(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return;
        var p = configuredPath.Trim();
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p.TrimStart('~').TrimStart('/', '\\'));
        if (!Path.IsPathRooted(p)) return;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
        try
        {
            var info = new DirectoryInfo(full);
            _dir = info.Exists ? (info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full) : full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _dir = null; }
    }

    public bool IsConfigured => _dir is not null;
    public string? SharedDirectory => _dir;

    public async Task<IReadOnlyList<Lesson>> LoadAllAsync(CancellationToken ct)
    {
        if (_dir is null || !Directory.Exists(_dir)) return [];
        string[] files;
        try { files = Directory.GetFiles(_dir, "*.md", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        var list = new List<Lesson>();
        foreach (var f in files.Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(f);
            if (!LessonStore.IsValidId(id) || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(f)), _dir, StringComparison.Ordinal)) continue;
            try
            {
                var info = new FileInfo(f);
                if (!info.Exists || info.Length > LessonStore.MaxFileBytes || info.LinkTarget is not null) continue;
                var text = await File.ReadAllTextAsync(f, ct).ConfigureAwait(false);
                if (LessonStore.Parse(id, text) is { } l) list.Add(l with { Shared = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    public Task<bool> ExistsAsync(string id, CancellationToken ct) =>
        Task.FromResult(_dir is not null && LessonStore.IsValidId(id) && File.Exists(Path.Combine(_dir, id + ".md")));

    public async Task<Result> PublishAsync(Lesson lesson, bool overwrite, CancellationToken ct)
    {
        if (_dir is null) return Result.Fail("lessons.shared_not_configured", "Ass:SharedLessonsPath is not configured.");
        if (!LessonStore.IsValidId(lesson.Id)) return Result.Fail("lessons.invalid", $"'{lesson.Id}' is not a valid lesson id.");
        var path = Path.Combine(_dir, lesson.Id + ".md");
        try
        {
            Directory.CreateDirectory(_dir);
            if (new FileInfo(path).LinkTarget is not null) return Result.Fail("lessons.write_failed", "The target is a symbolic link; refusing to write through it.");
            if (File.Exists(path) && !overwrite) return Result.Fail("lessons.exists", $"A shared lesson '{lesson.Id}' already exists.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result.Fail("lessons.write_failed", ex.Message); }
        return await LessonStore.WriteAsync(_dir, lesson with { Shared = true, Retired = false }, ct, overwrite).ConfigureAwait(false);
    }
}

/// <summary>
/// The lesson store the application uses: the repository's own lessons (<see cref="LessonStore"/>, the only part ever written by the agent) plus an
/// optional read-only shared directory. Rule for a shared lesson with id X: it is visible only when this repository has no file .ass/lessons/X.md.
/// An active local X overrides it; a retired local X (a tombstone, created by /learn forget X) hides it. Shared lessons rank below local ones of equal
/// score. Hits, helped and misled are never recorded for shared lessons, so their files are never modified by use, ratings or prune.
/// </summary>
internal sealed class CompositeLessonStore(LessonStore local, SharedLessonSource shared) : ILessonStore, ISharedLessons
{
    public string DirectoryPath => local.DirectoryPath;
    public bool IsConfigured => shared.IsConfigured;
    public string? SharedDirectory => shared.SharedDirectory;
    public Task<bool> ExistsAsync(string id, CancellationToken ct) => shared.ExistsAsync(id, ct);
    public Task<Result> PublishAsync(Lesson lesson, bool overwrite, CancellationToken ct) => shared.PublishAsync(lesson, overwrite, ct);

    private async Task<IReadOnlyList<Lesson>> VisibleSharedAsync(CancellationToken ct)
    {
        if (!shared.IsConfigured) return [];
        var all = await shared.LoadAllAsync(ct).ConfigureAwait(false);
        if (all.Count == 0) return [];
        var ids = await local.LocalIdsAsync(ct).ConfigureAwait(false);
        return all.Where(l => !ids.Contains(l.Id)).ToList();
    }

    public async Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct)
    {
        var mine = await local.ListAsync(includeRetired, ct).ConfigureAwait(false);
        var theirs = (await VisibleSharedAsync(ct).ConfigureAwait(false)).Where(l => includeRetired || !l.Retired);
        return mine.Concat(theirs.OrderByDescending(l => l.Created).ThenBy(l => l.Id, StringComparer.Ordinal)).ToList();
    }

    public async Task<Lesson?> GetAsync(string id, CancellationToken ct) =>
        await local.GetAsync(id, ct).ConfigureAwait(false)
        ?? (await VisibleSharedAsync(ct).ConfigureAwait(false)).FirstOrDefault(l => l.Id == id);

    public async Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct)
    {
        var terms = LessonStore.QueryTerms(query);
        if (terms.Count == 0 || max <= 0) return [];
        var mine = await local.SearchAsync(query, 1000, minScore, ct).ConfigureAwait(false);
        var theirs = new List<LessonMatch>();
        foreach (var l in (await VisibleSharedAsync(ct).ConfigureAwait(false)).Where(l => !l.Retired))
        {
            var score = LessonStore.Score(l, terms);
            if (score >= Math.Max(1, minScore)) theirs.Add(new LessonMatch(l, score));
        }
        // Same score: the repository's own lesson first, then the shared one (the order of each group is the local store's order).
        return mine.Select(m => (m, rank: 0)).Concat(theirs.OrderByDescending(m => m.Score).ThenByDescending(m => m.Lesson.Created).ThenBy(m => m.Lesson.Id, StringComparer.Ordinal).Select(m => (m, rank: 1)))
            .OrderByDescending(x => x.m.Score).ThenBy(x => x.rank).Select(x => x.m).Take(max).ToList();
    }

    public Task<Result<LessonSaved>> SaveAsync(LessonDraft draft, CancellationToken ct) => local.SaveAsync(draft, ct);

    /// <summary>Counts uses of local lessons only; shared ones are left untouched.</summary>
    public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) => local.MarkUsedAsync(ids, ct);

    public async Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct)
    {
        var r = await local.RateAsync(id, verdict, ct).ConfigureAwait(false);
        if (r.IsSuccess || await GetSharedAsync(id, ct).ConfigureAwait(false) is null) return r;
        return Result<Lesson>.Fail("lessons.shared_readonly", $"'{id}' is a shared lesson: it is read-only and its counters are not recorded. Retire it locally with /learn forget {id} if it misleads.");
    }

    public async Task<Result> RetireAsync(string id, CancellationToken ct)
    {
        var r = await local.RetireAsync(id, ct).ConfigureAwait(false);
        if (r.IsSuccess) return r;
        return await GetSharedAsync(id, ct).ConfigureAwait(false) is { } s ? await local.WriteTombstoneAsync(s, ct).ConfigureAwait(false) : r;
    }

    private async Task<Lesson?> GetSharedAsync(string id, CancellationToken ct) =>
        LessonStore.IsValidId(id) ? (await VisibleSharedAsync(ct).ConfigureAwait(false)).FirstOrDefault(l => l.Id == id) : null;
}
