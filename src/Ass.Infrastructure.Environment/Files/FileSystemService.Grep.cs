using System.Buffers;
using System.Text.RegularExpressions;
using Ass.Application.Features.Files;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>Content search.</summary>
internal sealed partial class FileSystemService
{
    /// <summary>Upper bound on files scanned at once by grep. 1 scans sequentially; the results are identical either way.</summary>
    internal static int GrepParallelism { get; set; } = Math.Min(System.Environment.ProcessorCount, 8);

    /// <summary>Counting goes on after the result is full, but not beyond this many matches: the exact number no longer matters then.</summary>
    internal const int MaxCountedMatches = 100_000;
    /// <summary>Files still scanned after the result is full. Both limits count in path order (no clock), so the outcome is reproducible.</summary>
    internal int MaxFilesAfterFull { get; init; } = 50_000;
    /// <summary>Matches held in memory to choose the sample from. After that every file only adds its first one, enough to represent it.</summary>
    private const int MaxHeldMatches = 10_000;

    /// <summary>Matches of one file: the first ones in line order, how many there are, and whether the regex timed out after them.</summary>
    private sealed record FileScan(string Path, IReadOnlyList<GrepMatch> Matches, int Count, bool TimedOut);

    public Task<Result<GrepResult>> GrepAsync(GrepOptions options, CancellationToken ct)
    {
        Regex rx;
        try
        {
            rx = new Regex(options.Pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant | (options.IgnoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex) { return Task.FromResult(Result<GrepResult>.Fail("grep.invalid_pattern", ex.Message)); }

        Regex? fileFilter = null;
        IReadOnlyList<string>? prefix = null;
        if (!string.IsNullOrWhiteSpace(options.Glob))
        {
            if (options.Glob.Contains("..")) return Task.FromResult(Result<GrepResult>.Fail("path.outside_root", "Glob must not contain '..'."));
            try { (fileFilter, prefix) = CompileFileGlob(options.Glob); }
            catch (ArgumentException ex) { return Task.FromResult(Result<GrepResult>.Fail("glob.invalid", ex.Message)); }
        }
        var max = Math.Clamp(options.MaxResults, 1, 5000);
        var keep = options.FilesOnly ? 0 : max;
        var context = Math.Max(0, options.ContextLines);
        var parallelism = Math.Max(1, GrepParallelism);

        return Task.Run(() =>
        {
            var paths = WorkspaceWalker.EnumerateFiles(_root.RootPath, ct, directoryPrefix: prefix, prefixIgnoreCase: GlobIgnoresCase)
                .Where(rel => fileFilter is null || fileFilter.IsMatch(rel));
            // Files are scanned concurrently but merged strictly in walk order, so matches, counts, the point where counting stops and the
            // point at which a timeout is reported are the same as for a sequential scan.
            var scans = parallelism == 1
                ? paths.Select(rel => ScanFile(rel, rx, keep, context, ct))
                : paths.AsParallel().AsOrdered().WithDegreeOfParallelism(parallelism).WithCancellation(ct).Select(rel => ScanFile(rel, rx, keep, context, ct));

            var matches = new List<GrepMatch>();
            var files = new List<GrepFile>();
            var areaOf = AreaLookup();
            var (total, afterFull) = (0, 0);
            string? stoppedAt = null;
            try
            {
                foreach (var scan in scans)
                {
                    if (scan.Count > 0)
                    {
                        total += scan.Count;
                        files.Add(new GrepFile(scan.Path, scan.Count, areaOf(scan.Path)));
                        matches.AddRange(matches.Count < MaxHeldMatches ? scan.Matches : scan.Matches.Take(1));
                    }
                    // A pattern that is too slow fails the search, unless it has already filled the result: then only the count ends early.
                    if (scan.TimedOut && total < max) return Result<GrepResult>.Fail("grep.timeout", "Regex evaluation timed out.");
                    if (scan.TimedOut || (total > max && (total >= MaxCountedMatches || ++afterFull > MaxFilesAfterFull))) { stoppedAt = scan.Path; break; }
                }
            }
            catch (AggregateException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            IReadOnlyList<GrepMatch> shown = total <= max || options.FilesOnly ? matches : GrepSample.Take(matches, GrepSample.Rank(matches, files), max);
            return Result<GrepResult>.Ok(new GrepResult(shown, files, stoppedAt));
        }, ct);
    }

    /// <summary>
    /// Names the part of the solution a file belongs to: the nearest directory with a .csproj above it, else its top directory. A project in
    /// the workspace root does not count, it would put everything into one area. The disk is asked, not the walk, which may be limited to a
    /// subtree or end before it meets the project file.
    /// </summary>
    private Func<string, string> AreaLookup()
    {
        var known = new Dictionary<string, string?>(StringComparer.Ordinal) { [""] = null };
        return rel => ProjectOf(Parent(rel)) ?? (rel.IndexOf('/') is > 0 and var end ? rel[..end] : ".");

        static string Parent(string rel) => rel.LastIndexOf('/') is > 0 and var end ? rel[..end] : "";

        string? ProjectOf(string directory)
        {
            if (known.TryGetValue(directory, out var project)) return project;
            try { project = Directory.EnumerateFiles(Path.Combine(_root.RootPath, directory), "*.csproj").Any() ? directory : ProjectOf(Parent(directory)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { project = ProjectOf(Parent(directory)); }
            return known[directory] = project;
        }
    }

    /// <summary>Counts the matching lines of a file and returns the first <paramref name="keep"/> of them.</summary>
    private FileScan ScanFile(string rel, Regex rx, int keep, int context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TextFileReader.TryRead(Path.Combine(_root.RootPath, rel), MaxFileBytes, out var chars, out var length)) return new FileScan(rel, [], 0, false);
        try
        {
            var matches = new List<GrepMatch>();
            var hits = context > 0 ? new List<int>() : null;   // the lines of all matches, also of those not kept
            var (count, lineNo, timedOut) = (0, 0, false);
            var rest = chars.AsSpan(0, length);
            while (true)
            {
                // Like Split('\n'): text after the last line feed is a line too, even when empty.
                var nl = rest.IndexOf('\n');
                var line = (nl < 0 ? rest : rest[..nl]).TrimEnd('\r');
                lineNo++;
                bool hit;
                try { hit = rx.IsMatch(line); }
                catch (RegexMatchTimeoutException) { timedOut = true; break; }
                if (hit)
                {
                    count++;
                    hits?.Add(lineNo);
                    if (matches.Count < keep) matches.Add(new GrepMatch(rel, lineNo, CutLine(line)));
                }
                if (nl < 0) break;
                rest = rest[(nl + 1)..];
            }
            if (hits is not null) AddContext(chars.AsSpan(0, length), matches, hits, context);
            return new FileScan(rel, matches, count, timedOut);
        }
        finally { ArrayPool<char>.Shared.Return(chars); }
    }

    private static string CutLine(ReadOnlySpan<char> line) => line.Length > MaxLineChars ? string.Concat(line[..MaxLineChars], "...") : line.ToString();

    /// <summary>
    /// Gives every match its surroundings. A second pass over the text, so that the many files without a match never pay for it and only
    /// lines that are needed become strings.
    /// </summary>
    private static void AddContext(ReadOnlySpan<char> text, List<GrepMatch> matches, List<int> hits, int context)
    {
        var lines = new List<GrepLine>();
        var (lineNo, open, hit) = (0, 0, 0);
        while (text.Length > 0 || lineNo == 0)
        {
            var nl = text.IndexOf('\n');
            lineNo++;
            while (open < matches.Count && matches[open].Line + context < lineNo) open++;   // the first match whose surroundings have not ended
            if (open == matches.Count) break;
            while (hit < hits.Count && hits[hit] < lineNo) hit++;
            if (lineNo >= matches[open].Line - context)
                lines.Add(new GrepLine(lineNo, CutLine((nl < 0 ? text : text[..nl]).TrimEnd('\r')), hit < hits.Count && hits[hit] == lineNo));
            if (nl < 0) break;
            text = text[(nl + 1)..];
        }
        var from = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var at = matches[i].Line;
            while (from < lines.Count && lines[from].Line < at - context) from++;
            var to = from;
            while (to < lines.Count && lines[to].Line <= at + context) to++;
            // An empty line after the last line feed is not part of the text, unless it is the match itself.
            matches[i] = matches[i] with { Context = to > from && lines[to - 1].Line >= at ? lines.GetRange(from, to - from) : [.. lines.GetRange(from, to - from), new GrepLine(at, matches[i].Text, true)] };
        }
    }
}
