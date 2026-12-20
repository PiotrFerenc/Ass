using System.Globalization;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Persistence;

/// <summary>
/// Lessons as Markdown files with a small front matter in <c>&lt;workspace&gt;/.ass/lessons/</c>. Every path is confined to the workspace
/// (a symlinked .ass/lessons that leaves it contributes nothing and cannot be written), ids are slugs so a lesson can never name another path,
/// writes are atomic (temp file + move) and serialised.
/// <para>
/// Parsed files are cached (<see cref="LessonFileCache"/>), so a search costs a directory listing, not a read and parse of every file.
/// The use counters (Hits, LastUsed) live in <see cref="LessonUsageFile"/> rather than in the lesson files: every lesson returned by this
/// store carries the counters from that file when it has an entry for the lesson, and the values from the lesson's own file otherwise.
/// The hits and last_used lines of a lesson file are kept as they are and no longer updated.
/// </para>
/// </summary>
internal sealed class LessonStore(IWorkspaceRoot root, TimeProvider? clock = null) : ILessonStore
{
    internal const int MaxActiveLessons = 200;
    internal const int MaxFileBytes = 16 * 1024;
    internal const double MergeSimilarity = 0.6;
    private static readonly string[] DirParts = [".ass", "lessons"];
    private static readonly string[] Stopwords =
        ["the", "and", "for", "with", "that", "this", "from", "into", "are", "was", "not", "use", "dla", "oraz", "jest", "nie", "ale", "jak", "tego", "przez", "ten", "tej", "sie"];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LessonFileCache _files = new(shared: false);
    private readonly LessonUsageFile _usage = new(root);

    public string DirectoryPath => ".ass/lessons";

    // ---- read side ----

    public async Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) =>
        Listed((await LoadIndexedAsync(ct).ConfigureAwait(false)).Select(x => x.Lesson), includeRetired);

    internal static IReadOnlyList<Lesson> Listed(IEnumerable<Lesson> all, bool includeRetired) =>
        all.Where(l => includeRetired || !l.Retired).OrderByDescending(l => l.Created).ThenBy(l => l.Id, StringComparer.Ordinal).ToList();

    public async Task<Lesson?> GetAsync(string id, CancellationToken ct)
    {
        if (!IsValidId(id)) return null;
        var dir = ReadDirectory();
        if (dir is null) return null;
        var raw = await _files.LoadOneAsync(dir, id, ct).ConfigureAwait(false);
        return raw is null ? null : WithUsage(raw.Lesson, await _usage.ReadAsync(ct).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct)
    {
        var terms = QueryTerms(query);
        if (terms.Count == 0 || max <= 0) return [];
        return Rank(await LoadIndexedAsync(ct).ConfigureAwait(false), terms, minScore).Take(max).ToList();
    }

    /// <summary>Active lessons that reach <paramref name="minScore"/>, best first (score, then confirmations + hits, then newest, then id).</summary>
    internal static IEnumerable<LessonMatch> Rank(IEnumerable<IndexedLesson> lessons, IReadOnlyList<string> terms, int minScore)
    {
        var matches = new List<LessonMatch>();
        foreach (var l in lessons)
        {
            if (l.Lesson.Retired) continue;
            var score = l.Score(terms);
            if (score >= Math.Max(1, minScore)) matches.Add(new LessonMatch(l.Lesson, score));
        }
        return matches.OrderByDescending(m => m.Score).ThenByDescending(m => m.Lesson.Confirmations + m.Lesson.Hits)
            .ThenByDescending(m => m.Lesson.Created).ThenBy(m => m.Lesson.Id, StringComparer.Ordinal);
    }

    /// <summary>Every lesson file of this repository (retired ones included) with its scoring index and the current use counters. One directory pass.</summary>
    internal async Task<IReadOnlyList<IndexedLesson>> LoadIndexedAsync(CancellationToken ct)
    {
        var raw = await LoadRawAsync(ct).ConfigureAwait(false);
        if (raw.Count == 0) return raw;
        var usage = await _usage.ReadAsync(ct).ConfigureAwait(false);
        return usage.Count == 0 ? raw : raw.Select(x => x.WithCounters(WithUsage(x.Lesson, usage))).ToList();
    }

    private static Lesson WithUsage(Lesson l, IReadOnlyDictionary<string, LessonUsage> usage) =>
        usage.TryGetValue(l.Id, out var u) ? l with { Hits = u.Hits, LastUsed = u.LastUsed } : l;

    internal static List<string> QueryTerms(string query) => Tokens(query).Select(Stem).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Keyword score of a lesson for the (stemmed) query terms; shared with the shared-lessons source so both rank alike.</summary>
    internal static int Score(Lesson l, IReadOnlyList<string> terms) => new IndexedLesson(l).Score(terms);

    /// <summary>Writes a retired copy of <paramref name="shared"/> as .ass/lessons/&lt;id&gt;.md: the local tombstone that hides a shared lesson in this repository.</summary>
    internal async Task<Result> WriteTombstoneAsync(Lesson shared, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = WriteDirectory();
            if (dir.IsFailure) return Result.Fail(dir.Error!);
            // Counters left behind by an earlier local lesson of the same id do not belong to the tombstone.
            await _usage.UpdateAsync(u => u.Remove(shared.Id), ct).ConfigureAwait(false);
            return await WriteLocalAsync(dir.Value, shared with { Shared = false, Retired = true, Hits = 0, Helped = 0, Misled = 0, LastUsed = null }, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Ids of every lesson file in this repository, retired ones included (they shadow shared lessons of the same id).</summary>
    internal async Task<HashSet<string>> LocalIdsAsync(CancellationToken ct) =>
        (await LoadRawAsync(ct).ConfigureAwait(false)).Select(l => l.Lesson.Id).ToHashSet(StringComparer.Ordinal);

    // ---- write side ----

    public async Task<Result<LessonSaved>> SaveAsync(LessonDraft draft, CancellationToken ct)
    {
        var clean = Clean(draft);
        if (clean.IsFailure) return Result<LessonSaved>.Fail(clean.Error!);
        var d = clean.Value;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = WriteDirectory();
            if (dir.IsFailure) return Result<LessonSaved>.Fail(dir.Error!);
            // File values throughout: what is written back must not copy counters out of the usage file into the lesson file.
            var existing = (await LoadRawAsync(ct).ConfigureAwait(false)).Select(x => x.Lesson);
            var active = existing.Where(l => !l.Retired).ToList();

            var similar = active.Where(l => l.Kind == d.Kind).Select(l => (Lesson: l, Sim: Similarity(l, d))).Where(x => x.Sim >= MergeSimilarity)
                .OrderByDescending(x => x.Sim).FirstOrDefault();
            if (similar.Lesson is { } target)
            {
                var merged = target with
                {
                    Rule = d.Rule,
                    Situation = d.Situation.Length >= target.Situation.Length ? d.Situation : target.Situation,
                    Evidence = Cap(string.Join(" | ", new[] { target.Evidence, d.Evidence }.Where(s => !string.IsNullOrWhiteSpace(s))), 600),
                    Tags = Union(target.Tags, d.Tags, 8),
                    Paths = Union(target.Paths, d.Paths, 5),
                    Confirmations = target.Confirmations + 1,
                };
                var w = await WriteLocalAsync(dir.Value, merged, ct).ConfigureAwait(false);
                return w.IsFailure ? Result<LessonSaved>.Fail(w.Error!)
                    : Result<LessonSaved>.Ok(new LessonSaved(WithUsage(merged, await _usage.ReadAsync(ct).ConfigureAwait(false)), true));
            }

            if (active.Count >= MaxActiveLessons)
                return Result<LessonSaved>.Fail("lessons.full", $"There are already {MaxActiveLessons} active lessons; retire some first (/learn forget <id>).");

            var id = UniqueId(dir.Value, Slug(d.Title));
            var lesson = new Lesson(id, d.Title, d.Kind, d.Situation, d.Rule, d.Evidence, d.Tags, d.Paths, _clock.GetUtcNow(), null, 0, 1, false);
            var written = await WriteLocalAsync(dir.Value, lesson, ct).ConfigureAwait(false);
            // A new lesson starts at zero even when its id was used before (the file was deleted, its counters stayed behind).
            if (written.IsSuccess) await _usage.UpdateAsync(u => u.Remove(id), ct).ConfigureAwait(false);
            return written.IsFailure ? Result<LessonSaved>.Fail(written.Error!) : Result<LessonSaved>.Ok(new LessonSaved(lesson, false));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Counts a use of each existing lesson. The lesson files are not touched: all counters go to the usage file in one write.</summary>
    public async Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var wanted = ids.Where(IsValidId).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = ReadDirectory();
            if (dir is null) return;
            var found = new List<Lesson>();
            foreach (var id in wanted)
                if (await _files.LoadOneAsync(dir, id, ct).ConfigureAwait(false) is { } l) found.Add(l.Lesson);
            if (found.Count == 0) return;
            var now = _clock.GetUtcNow();
            await _usage.UpdateAsync(usage =>   // best effort
            {
                foreach (var l in found)
                    usage[l.Id] = new LessonUsage((usage.TryGetValue(l.Id, out var u) ? u.Hits : l.Hits) + 1, now);
                return true;
            }, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct)
    {
        if (!IsValidId(id)) return Result<Lesson>.Fail("lessons.not_found", $"No lesson '{id}'.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = ReadDirectory();
            var l = dir is null ? null : (await _files.LoadOneAsync(dir, id, ct).ConfigureAwait(false))?.Lesson;
            if (l is null) return Result<Lesson>.Fail("lessons.not_found", $"No lesson '{id}'.");
            var rated = verdict == LessonVerdict.Helped ? l with { Helped = l.Helped + 1 } : l with { Misled = l.Misled + 1 };
            var w = await WriteLocalAsync(dir!, rated, ct).ConfigureAwait(false);
            return w.IsFailure ? Result<Lesson>.Fail(w.Error!) : Result<Lesson>.Ok(WithUsage(rated, await _usage.ReadAsync(ct).ConfigureAwait(false)));
        }
        finally { _gate.Release(); }
    }

    public async Task<Result> RetireAsync(string id, CancellationToken ct)
    {
        if (!IsValidId(id)) return Result.Fail("lessons.not_found", $"No lesson '{id}'.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = ReadDirectory();
            var l = dir is null ? null : (await _files.LoadOneAsync(dir, id, ct).ConfigureAwait(false))?.Lesson;
            if (l is null) return Result.Fail("lessons.not_found", $"No lesson '{id}'.");
            if (l.Retired) return Result.Ok();
            var w = await WriteLocalAsync(dir!, l with { Retired = true }, ct).ConfigureAwait(false);
            return w;
        }
        finally { _gate.Release(); }
    }

    // ---- files ----

    /// <summary>The lessons directory when it exists and resolves inside the workspace; otherwise null.</summary>
    private string? ReadDirectory()
    {
        var abs = Path.Combine(root.RootPath, Path.Combine(DirParts));
        if (!Directory.Exists(abs)) return null;
        if (root.Resolve(".ass").IsFailure) return null;
        var r = root.Resolve(string.Join('/', DirParts));
        return r.IsFailure ? null : r.Value;
    }

    private Result<string> WriteDirectory()
    {
        try { Directory.CreateDirectory(Path.Combine(root.RootPath, Path.Combine(DirParts))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<string>.Fail("lessons.write_failed", ex.Message); }
        var dir = ReadDirectory();
        return dir is null ? Result<string>.Fail("path.outside_root", "The lessons directory resolves outside the workspace.") : Result<string>.Ok(dir);
    }

    /// <summary>The lesson files as they are on disk (counters as written in the files), through the cache.</summary>
    private async Task<IReadOnlyList<IndexedLesson>> LoadRawAsync(CancellationToken ct)
    {
        var dir = ReadDirectory();
        return dir is null ? [] : await _files.LoadAllAsync(dir, ct).ConfigureAwait(false);
    }

    /// <summary>Writes a lesson file of this repository and makes sure the cache reads it again.</summary>
    private async Task<Result> WriteLocalAsync(string dir, Lesson l, CancellationToken ct)
    {
        try { return await WriteAsync(dir, l, ct).ConfigureAwait(false); }
        finally { _files.Forget(dir, l.Id); }
    }

    internal static async Task<Result> WriteAsync(string dir, Lesson l, CancellationToken ct, bool overwrite = true)
    {
        var path = Path.Combine(dir, l.Id + ".md");
        var tmp = Path.Combine(dir, $".{l.Id}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(tmp, Serialize(l), new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite);
            return Result.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("lessons.write_failed", ex.Message);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
    }

    // ---- format ----

    internal static string Serialize(Lesson l)
    {
        var sb = new StringBuilder("---\n");
        sb.Append("id: ").Append(l.Id).Append('\n');
        sb.Append("title: ").Append(l.Title).Append('\n');
        sb.Append("kind: ").Append(l.Kind == LessonKind.Antipattern ? "antipattern" : "practice").Append('\n');
        sb.Append("tags: ").Append(string.Join(", ", l.Tags)).Append('\n');
        sb.Append("paths: ").Append(string.Join(" | ", l.Paths)).Append('\n');
        sb.Append("created: ").Append(l.Created.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("last_used: ").Append(l.LastUsed?.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("hits: ").Append(l.Hits.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("confirmations: ").Append(l.Confirmations.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("helped: ").Append(l.Helped.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("misled: ").Append(l.Misled.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("status: ").Append(l.Retired ? "retired" : "active").Append('\n');
        if (l.Shared) sb.Append("scope: shared\n");
        sb.Append("---\n\n## Situation\n").Append(l.Situation).Append("\n\n## Rule\n").Append(l.Rule).Append('\n');
        if (!string.IsNullOrWhiteSpace(l.Evidence)) sb.Append("\n## Evidence\n").Append(l.Evidence).Append('\n');
        return sb.ToString();
    }

    internal static Lesson? Parse(string fileId, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "---") return null;
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 1;
        for (; i < lines.Length && lines[i].Trim() != "---"; i++)
        {
            var c = lines[i].IndexOf(':');
            if (c > 0) meta[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }
        if (i >= lines.Length) return null;
        var sections = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
        StringBuilder? cur = null;
        for (i++; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("## ", StringComparison.Ordinal)) { cur = sections[lines[i][3..].Trim()] = new StringBuilder(); continue; }
            cur?.Append(lines[i]).Append('\n');
        }
        string Sec(string n) => sections.TryGetValue(n, out var b) ? b.ToString().Trim() : "";
        meta.TryGetValue("title", out var title);
        var rule = Sec("Rule");
        if (string.IsNullOrWhiteSpace(title) || rule.Length == 0 || !IsValidId(fileId)) return null;
        DateTimeOffset? Date(string k) => meta.TryGetValue(k, out var v) && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;
        int Int(string k) => meta.TryGetValue(k, out var v) && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        List<string> Split(string k, string sep) => meta.TryGetValue(k, out var v)
            ? v.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : [];
        var evidence = Sec("Evidence");
        return new Lesson(fileId, title, meta.GetValueOrDefault("kind") == "antipattern" ? LessonKind.Antipattern : LessonKind.Practice,
            Sec("Situation"), rule, evidence.Length == 0 ? null : evidence, Split("tags", ","), Split("paths", "|"),
            Date("created") ?? DateTimeOffset.UnixEpoch, Date("last_used"), Int("hits"), Math.Max(1, Int("confirmations")),
            meta.GetValueOrDefault("status") == "retired", Int("helped"), Int("misled"), meta.GetValueOrDefault("scope") == "shared");
    }

    // ---- validation and text helpers ----

    private static Result<LessonDraft> Clean(LessonDraft d)
    {
        var title = Cap(OneLine(d.Title), 100);
        var rule = Cap(OneLine(d.Rule), 500);
        if (title.Length == 0 || rule.Length == 0) return Result<LessonDraft>.Fail("lessons.invalid", "A lesson needs a title and a rule.");
        if (d.Title.Contains('\0') || d.Rule.Contains('\0') || (d.Situation?.Contains('\0') ?? false)) return Result<LessonDraft>.Fail("lessons.invalid", "Text contains a NUL character.");
        var ev = Cap(OneLine(d.Evidence), 300);
        return Result<LessonDraft>.Ok(new LessonDraft(title, d.Kind, Cap(OneLine(d.Situation), 400), rule, ev.Length == 0 ? null : ev,
            CleanList(d.Tags, 8, 30, lower: true), CleanList(d.Paths, 5, 120, lower: false)));
    }

    private static List<string> CleanList(IEnumerable<string>? items, int max, int maxLen, bool lower) =>
        (items ?? []).Select(s => Cap(OneLine(s), maxLen)).Select(s => lower ? s.ToLowerInvariant() : s)
            .Where(s => s.Length > 0 && !s.Contains(',') && !s.Contains('|')).Distinct(StringComparer.Ordinal).Take(max).ToList();

    private static IReadOnlyList<string> Union(IReadOnlyList<string> a, IReadOnlyList<string> b, int max) => a.Concat(b).Distinct(StringComparer.Ordinal).Take(max).ToList();

    /// <summary>Single line, so text can never forge a front-matter key or a "## " section heading.</summary>
    private static string OneLine(string? s) => string.Join(' ', (s ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    internal static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 80 && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') && id[0] != '-';

    internal static string Slug(string title)
    {
        var sb = new StringBuilder();
        foreach (var c in Normalize(title))
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        if (s.Length > 60) s = s[..60].Trim('-');
        return s.Length == 0 ? "lesson" : s;
    }

    private static string UniqueId(string dir, string slug)
    {
        var id = slug;
        for (var n = 2; File.Exists(Path.Combine(dir, id + ".md")); n++) id = $"{slug}-{n}";
        return id;
    }

    /// <summary>Lower case, without diacritics (including Polish ł), so "zażółć" and "zazolc" meet.</summary>
    internal static string Normalize(string s)
    {
        var d = s.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString();
    }

    internal static IEnumerable<string> Tokens(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in Normalize(s).Append(' '))
        {
            if (char.IsLetterOrDigit(c)) { sb.Append(c); continue; }
            if (sb.Length >= 3 && !Stopwords.Contains(sb.ToString())) yield return sb.ToString();
            sb.Clear();
        }
    }

    /// <summary>Crude stem (first 5 letters) so "migrations"/"migration" and simple Polish inflections meet.</summary>
    internal static string Stem(string t) => t.Length > 5 ? t[..5] : t;

    private static double Similarity(Lesson l, LessonDraft d)
    {
        var titleSim = Jaccard(Tokens(l.Title), Tokens(d.Title));
        var ruleSim = Jaccard(Tokens(l.Title + " " + l.Rule), Tokens(d.Title + " " + d.Rule));
        return Math.Max(titleSim, ruleSim);
    }

    private static double Jaccard(IEnumerable<string> a, IEnumerable<string> b)
    {
        var x = a.Select(Stem).ToHashSet(StringComparer.Ordinal);
        var y = b.Select(Stem).ToHashSet(StringComparer.Ordinal);
        if (x.Count == 0 || y.Count == 0) return 0;
        return (double)x.Intersect(y).Count() / x.Union(y).Count();
    }
}
