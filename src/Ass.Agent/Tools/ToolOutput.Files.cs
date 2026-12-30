using System.Globalization;
using System.Text;
using Ass.Application.Features.Files;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Agent.Tools;

/// <summary>Results of grep and read_files.</summary>
internal static partial class ToolOutput
{
    /// <summary>A line of a sample is only there to be recognised; one line of a minified file must not use up the room of all others.</summary>
    private const int SampleLineChars = 200;
    /// <summary>Together with the headline this keeps the overview well below the 6000 characters a sub-agent gets to see.</summary>
    private const int MaxAreas = 15, MaxAreaChars = 100;

    /// <summary>
    /// All matches as "path:line: text" (or blocks with context), when they fit. Otherwise totals and their distribution come first,
    /// because that is what tells the model how to narrow the search, and then as many matches of a spread sample as there is room for.
    /// </summary>
    public static string Grep(GrepResult r, int max = MaxChars)
    {
        if (r.TotalMatches == 0) return "No matches.";
        if (r.StoppedAt is null && r.Matches.Count == r.TotalMatches && Matches(r.Matches, int.MaxValue) is var all && all.Length <= max) return all;

        // Room for more matches is only worth suggesting when max_results was the limit, not the size of the output.
        string Overview(int shown) => $"{Totals(r)}. Too many to show: below is a sample of {shown}, spread over projects and files.\n{Areas(r)}"
            + $"Narrow the search with a stricter pattern or glob, or list the files with files_only{(shown == r.Matches.Count ? ", or raise max_results" : "")}.\n\n";
        var rank = GrepSample.Rank(r.Matches, r.Files);
        string Text(int count) => Overview(count) + Matches(GrepSample.Take(r.Matches, rank, count), SampleLineChars);

        // The more matches, the longer the text: search for the largest number that fits.
        var (fits, tooMany) = (0, r.Matches.Count + 1);
        while (tooMany - fits > 1)
        {
            var middle = (fits + tooMany) / 2;
            if (Text(middle).Length <= max) fits = middle; else tooMany = middle;
        }
        return Text(fits).TrimEnd();
    }

    /// <summary>Result of grep with files_only: "path: count", most matches first.</summary>
    public static string GrepFiles(GrepResult r, int maxFiles, int max = MaxChars)
    {
        if (r.Files.Count == 0) return "No matches.";
        var lines = r.Files.OrderByDescending(f => f.Matches).ThenBy(f => f.Path, StringComparer.Ordinal).Take(maxFiles)
            .Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Path}: {f.Matches}")).ToList();
        var all = $"{Totals(r)}:\n{string.Join('\n', lines)}";
        if (lines.Count == r.Files.Count && r.StoppedAt is null && all.Length <= max) return all;

        string Overview(int shown) => $"{Totals(r)}.\n{Areas(r)}"
            + (shown == r.Files.Count ? "" : $"Narrow the search with a stricter pattern or glob to see all files. The {shown} with the most matches:\n");
        var room = max - Overview(int.MaxValue).Length;   // the longest it can get
        var fits = lines.TakeWhile(l => (room -= l.Length + 1) >= 0).ToList();
        return Overview(fits.Count) + string.Join('\n', fits);
    }

    /// <summary>Result of glob: the paths that fit, and how many there are when that is not all of them.</summary>
    public static string Glob(IReadOnlyList<GlobMatch> files, int max = MaxChars)
    {
        if (files.Count == 0) return "No files matched.";
        var room = max - FileHintReserve;
        var fits = files.Take(MaxListLines).TakeWhile(f => (room -= f.Path.Length + 1) >= 0).Select(f => f.Path).ToList();
        var list = string.Join('\n', fits);
        return fits.Count == files.Count ? list : string.Create(CultureInfo.InvariantCulture, $"{list}\n[{fits.Count} of {files.Count} files shown; use a narrower pattern to see the others]");
    }

    private static string Totals(GrepResult r) =>
        (r.StoppedAt is null ? "" : "At least ") + $"{Count(r.TotalMatches, "match", "matches")} in {Count(r.Files.Count, "file", "files")}"
        + (r.StoppedAt is null ? "" : $" (counting stopped at {Shorten(r.StoppedAt, SampleLineChars)}; files after it in path order are not included)");

    /// <summary>Matches per project or directory; nothing when all are in the same one.</summary>
    private static string Areas(GrepResult r)
    {
        var areas = r.Files.GroupBy(f => f.Area, StringComparer.Ordinal).Select(g => (Name: g.Key, Files: g.Count(), Matches: g.Sum(f => f.Matches)))
            .OrderByDescending(a => a.Matches).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
        if (areas.Count < 2) return "";
        var sb = new StringBuilder("By project directory (outside of projects: top directory):\n");
        foreach (var a in areas.Take(MaxAreas)) sb.Append($"  {Shorten(a.Name, MaxAreaChars)}: {Count(a.Matches, "match", "matches")} in {Count(a.Files, "file", "files")}\n");
        if (areas.Count > MaxAreas) sb.Append($"  {areas.Count - MaxAreas} more: {Count(areas.Skip(MaxAreas).Sum(a => a.Matches), "match", "matches")}\n");
        return sb.ToString();
    }

    private static string Count(int n, string one, string many) => string.Create(CultureInfo.InvariantCulture, $"{n} {(n == 1 ? one : many)}");

    private static string Shorten(string text, int max) => text.Length > max ? text[..max] + "..." : text;

    /// <summary>
    /// One line per match or, with context, one block per file: the path, then its lines with '>' in front of the matching ones and "--"
    /// where lines are left out. Lines shared by neighbouring matches appear once.
    /// </summary>
    private static string Matches(IReadOnlyList<GrepMatch> matches, int lineChars)
    {
        var sb = new StringBuilder();
        if (matches.All(m => m.Context is null))
        {
            foreach (var m in matches) sb.Append(sb.Length > 0 ? "\n" : "").Append($"{m.Path}:{m.Line}: {Shorten(m.Text.TrimEnd(), lineChars)}");
            return sb.ToString();
        }
        foreach (var file in matches.GroupBy(m => m.Path, StringComparer.Ordinal))
        {
            sb.Append(sb.Length > 0 ? "\n" : "").Append(file.Key);
            var last = 0;
            foreach (var line in file.SelectMany(m => m.Context ?? [new GrepLine(m.Line, m.Text, true)]))
            {
                if (line.Line <= last) continue;
                if (last > 0 && line.Line > last + 1) sb.Append("\n  --");
                sb.Append($"\n{(line.IsMatch ? '>' : ' ')} {line.Line}: {Shorten(line.Text.TrimEnd(), lineChars)}");
                last = line.Line;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Result of read_files: per entry a header and the lines as read_file shows them, or its error. The entries share
    /// <paramref name="max"/> fairly: what short ones do not need goes to the longer ones, and an entry that is cut says where to go on.
    /// </summary>
    public static string Files(IReadOnlyList<FileRange?> asked, IReadOnlyList<Result<FileContent>> read, int max = MaxChars)
    {
        string Entry(int i, int limit) => read[i].IsSuccess
            ? File(read[i].Value, asked[i]?.OffsetLine, limit, f => $"=== {f.Path} ({f.TotalLines} lines total{EncodingNote(f)}) ===")
            : $"=== {Shorten(asked[i]?.Path ?? "(no path)", MaxAreaChars)} ===\n{Shorten(Error(read[i].Error!), 2 * MaxAreaChars)}";

        // An error alone must look like one: the runner, the renderer and the evals recognise a failed call by its first characters.
        var failed = read.All(r => r.IsFailure) ? $"ERROR [file.batch_failed]: No entry could be read.\n" : "";
        var room = max - failed.Length - 2 * (read.Count - 1);   // a blank line between entries
        // Shortest first: each may take an equal part of what is left, so the unused rest is passed on to the longer ones.
        var texts = new string[read.Count];
        var left = read.Count;
        foreach (var (i, whole) in read.Select((_, i) => (i, Entry(i, max + FileHintReserve))).OrderBy(e => e.Item2.Length).ToList())
        {
            var share = room / left--;
            texts[i] = whole.Length <= share ? whole : Entry(i, share);
            room -= texts[i].Length;
        }
        return failed + string.Join("\n\n", texts);
    }
}
