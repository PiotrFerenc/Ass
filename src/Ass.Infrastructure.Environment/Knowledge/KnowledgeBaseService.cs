using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// Read-only keyword search over a directory tree of text files (Ass:KnowledgeBasePath). Confined under that directory:
/// symlinks are never followed while walking, and explicit paths go through <see cref="WorkspaceRoot"/> (symlinks and '..' resolved).
/// Hidden entries (names starting with '.') and binary or oversized files are skipped.
/// </summary>
internal sealed class KnowledgeBaseService : IKnowledgeBase
{
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxFilesScanned = 50_000;
    private const int MaxListed = 1000;
    private const int MaxLinesPerHit = 3;
    private const int MaxLineChars = 300;
    private const int MaxResultsCap = 50;

    private readonly string? _configured;
    private readonly Lazy<Result<(WorkspaceRoot Root, FileSystemService Fs)>> _kb;

    /// <param name="configuredPath">Value of Ass:KnowledgeBasePath (null/blank = not configured). A leading '~' is the home directory.</param>
    public KnowledgeBaseService(string? configuredPath)
    {
        _configured = string.IsNullOrWhiteSpace(configuredPath) ? null : ExpandHome(configuredPath.Trim());
        _kb = new Lazy<Result<(WorkspaceRoot, FileSystemService)>>(Open);
    }

    private static string ExpandHome(string p)
    {
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), p.Length > 2 ? p[2..] : "");
        return p;
    }

    private Result<(WorkspaceRoot, FileSystemService)> Open()
    {
        if (_configured is null)
            return Result<(WorkspaceRoot, FileSystemService)>.Fail("kb.not_configured", "No knowledge base is configured. Set 'Ass:KnowledgeBasePath' in appsettings.json to a directory.");
        if (!Directory.Exists(_configured))
            return Result<(WorkspaceRoot, FileSystemService)>.Fail("kb.not_found", $"The knowledge-base directory '{_configured}' does not exist.");
        try
        {
            var root = new WorkspaceRoot(_configured);
            return (root, new FileSystemService(root));
        }
        catch (ArgumentException ex) { return Result<(WorkspaceRoot, FileSystemService)>.Fail("kb.invalid", ex.Message); }
    }

    // ---- read / list ---------------------------------------------------------------------

    public Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct)
    {
        var kb = _kb.Value;
        return kb.IsFailure ? Task.FromResult(Result<FileContent>.Fail(kb.Error!)) : kb.Value.Fs.ReadAsync(path, offsetLine, maxLines, ct);
    }

    public Task<Result<IReadOnlyList<KnowledgeEntry>>> ListAsync(string? path, CancellationToken ct)
    {
        var kb = _kb.Value;
        if (kb.IsFailure) return Task.FromResult(Result<IReadOnlyList<KnowledgeEntry>>.Fail(kb.Error!));
        var root = kb.Value.Root;
        var start = string.IsNullOrWhiteSpace(path) || path == "." ? Result<string>.Ok(root.RootPath) : root.Resolve(path);
        if (start.IsFailure) return Task.FromResult(Result<IReadOnlyList<KnowledgeEntry>>.Fail(start.Error!));
        if (!Directory.Exists(start.Value))
            return Task.FromResult(Result<IReadOnlyList<KnowledgeEntry>>.Fail("kb.not_found", $"'{path}' is not a directory in the knowledge base."));

        return Task.Run(() =>
        {
            var list = new List<KnowledgeEntry>();
            foreach (var abs in EnumerateFiles(start.Value, ct))
            {
                list.Add(new KnowledgeEntry(root.ToRelative(abs), SafeLength(abs)));
                if (list.Count >= MaxListed) break;
            }
            return Result<IReadOnlyList<KnowledgeEntry>>.Ok(list);
        }, ct);
    }

    // ---- search --------------------------------------------------------------------------

    public Task<Result<KnowledgeSearchResult>> SearchAsync(string query, string? glob, int maxResults, CancellationToken ct)
    {
        var kb = _kb.Value;
        if (kb.IsFailure) return Task.FromResult(Result<KnowledgeSearchResult>.Fail(kb.Error!));
        var root = kb.Value.Root;

        var terms = Tokenize(query);
        if (terms.Count == 0) return Task.FromResult(Result<KnowledgeSearchResult>.Fail("kb.invalid_query", "The query has no searchable words."));

        Regex? filter = null;
        if (!string.IsNullOrWhiteSpace(glob))
        {
            if (glob.Contains("..")) return Task.FromResult(Result<KnowledgeSearchResult>.Fail("path.outside_root", "Glob must not contain '..'."));
            try { filter = CompileGlob(glob); }
            catch (ArgumentException ex) { return Task.FromResult(Result<KnowledgeSearchResult>.Fail("glob.invalid", ex.Message)); }
        }
        var max = Math.Clamp(maxResults, 1, MaxResultsCap);

        return Task.Run(() =>
        {
            var hits = new List<KnowledgeHit>();
            var scanned = 0;
            foreach (var abs in EnumerateFiles(root.RootPath, ct))
            {
                var rel = root.ToRelative(abs);
                if (filter is not null && !filter.IsMatch(rel)) continue;
                if (++scanned > MaxFilesScanned) break;
                var hit = ScoreFile(abs, rel, terms);
                if (hit is not null) hits.Add(hit);
            }
            var ranked = hits.OrderByDescending(h => h.Score).ThenBy(h => h.Path, StringComparer.Ordinal).ToList();
            return Result<KnowledgeSearchResult>.Ok(new KnowledgeSearchResult(ranked.Take(max).ToList(), Math.Min(scanned, MaxFilesScanned), ranked.Count));
        }, ct);
    }

    private static KnowledgeHit? ScoreFile(string abs, string rel, IReadOnlyList<string> terms)
    {
        if (!TextFileReader.TryRead(abs, MaxFileBytes, out var chars, out var length)) return null;
        char[]? scratch = null;
        try
        {
            var present = new bool[terms.Count];
            var occurrences = 0;

            // File name counts too (a document called "deployment.md" is a strong signal).
            var nameFolded = Fold(Path.GetFileNameWithoutExtension(rel));
            var nameBonus = 0;
            for (var t = 0; t < terms.Count; t++)
                if (nameFolded.Contains(terms[t], StringComparison.Ordinal)) { present[t] = true; nameBonus += 5; }

            var text = chars.AsSpan(0, length);
            var best = new List<(int Index, int Start, int Length, int Terms, int Count)>();
            var headings = new List<(int Index, int Start, int Length)>(); // sections are only worked out for the lines that get reported
            var pos = 0;
            for (var i = 0; ; i++)
            {
                var nl = text[pos..].IndexOf('\n');
                var end = nl < 0 ? text.Length : pos + nl;
                var line = text[pos..end].TrimEnd('\r');
                if (line.Length > 0 && line[0] == '#') headings.Add((i, pos, line.Length));

                var folded = Fold(line, ref scratch);
                var lineTerms = 0;
                var lineCount = 0;
                for (var t = 0; t < terms.Count; t++)
                {
                    var c = CountOccurrences(folded, terms[t]);
                    if (c == 0) continue;
                    present[t] = true; lineTerms++; lineCount += c;
                }
                if (lineTerms > 0)
                {
                    occurrences += lineCount;
                    best.Add((i, pos, line.Length, lineTerms, lineCount));
                }
                if (nl < 0) break;
                pos = end + 1;
            }

            var distinct = present.Count(p => p);
            if (distinct == 0) return null;

            var chosen = new List<KnowledgeLine>(MaxLinesPerHit);
            foreach (var b in best.OrderByDescending(b => b.Terms).ThenByDescending(b => b.Count).ThenBy(b => b.Index).Take(MaxLinesPerHit).OrderBy(b => b.Index))
            {
                string? section = null;
                for (var h = headings.Count - 1; h >= 0; h--)
                {
                    if (headings[h].Index > b.Index) continue;
                    section = text.Slice(headings[h].Start, headings[h].Length).TrimStart("# ").Trim().ToString();
                    break;
                }
                chosen.Add(new KnowledgeLine(b.Index + 1, Clip(text.Slice(b.Start, b.Length).Trim().ToString()), section));
            }

            // Distinct terms dominate; occurrences break ties but saturate so a huge file cannot win by volume alone.
            var score = distinct * 100 + Math.Min(occurrences, 50) + nameBonus;
            return new KnowledgeHit(rel, score, distinct, chosen);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            if (scratch is not null) ArrayPool<char>.Shared.Return(scratch);
        }
    }

    // ---- helpers -------------------------------------------------------------------------

    private static IEnumerable<string> EnumerateFiles(string start, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            List<FileSystemInfo> entries;
            try { entries = [.. new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal)]; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            var subdirs = new List<string>();
            foreach (var e in entries)
            {
                if (e.Name.StartsWith('.')) continue;                  // .git, .obsidian, ...
                // never follow links out of the knowledge base (only reparse points can be links)
                if (e.Attributes.HasFlag(FileAttributes.ReparsePoint) && e.LinkTarget is not null) continue;
                if (e is DirectoryInfo) subdirs.Add(e.FullName);
                else yield return e.FullName;
            }
            for (var i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
    }

    private static long SafeLength(string abs)
    {
        try { return new FileInfo(abs).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static Regex CompileGlob(string pattern)
    {
        return GlobPattern.Compile(GlobPattern.ExpandBraces(pattern.Replace('\\', '/')).Select(Normalize).ToList(), ignoreCase: OperatingSystem.IsWindows());

        static string Normalize(string p)
        {
            p = p.TrimStart('/');
            if (p.StartsWith("./")) p = p[2..];
            return p.Contains('/') ? p : "**/" + p;
        }
    }

    private static List<string> Tokenize(string query) =>
        [.. Fold(query).Split([' ', '\t', '\r', '\n', ',', ';', '"'], StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)];

    /// <summary>Lower-case and strip diacritics, so "zażółć" matches "zazolc" and the other way round.</summary>
    internal static string Fold(string s)
    {
        // ASCII needs no normalisation: only upper-case letters change.
        if (Ascii.IsValid(s)) return s.AsSpan().ContainsAnyInRange('A', 'Z') ? s.ToLowerInvariant() : s;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToLowerInvariant(ch);
            sb.Append(c switch { 'ł' => 'l', 'ø' => 'o', 'đ' => 'd', 'ß' => 's', _ => c });
        }
        return sb.ToString();
    }

    /// <summary><see cref="Fold(string)"/> for a line of a file: ASCII lines (the usual case) are folded without allocating a string.</summary>
    private static ReadOnlySpan<char> Fold(ReadOnlySpan<char> line, ref char[]? scratch)
    {
        if (!Ascii.IsValid(line)) return Fold(line.ToString());
        if (!line.ContainsAnyInRange('A', 'Z')) return line;
        if (scratch is null || scratch.Length < line.Length)
        {
            if (scratch is not null) ArrayPool<char>.Shared.Return(scratch);
            scratch = ArrayPool<char>.Shared.Rent(line.Length);
        }
        Ascii.ToLower(line, scratch, out var written);
        return scratch.AsSpan(0, written);
    }

    private static int CountOccurrences(ReadOnlySpan<char> text, string term)
    {
        var n = 0;
        while (true)
        {
            var i = text.IndexOf(term, StringComparison.Ordinal);
            if (i < 0) return n;
            n++;
            text = text[(i + term.Length)..];
        }
    }

    private static string Clip(string s) => s.Length > MaxLineChars ? s[..MaxLineChars] + "..." : s;
}
