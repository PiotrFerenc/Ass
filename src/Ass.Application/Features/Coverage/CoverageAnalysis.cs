using System.Globalization;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Models;

namespace Ass.Application.Features.Coverage;

/// <summary>Covered and total lines and branches of a file, a project or the whole measurement.</summary>
public readonly record struct CoverageCount(int CoveredLines, int Lines, int CoveredBranches, int Branches)
{
    public int UncoveredLines => Lines - CoveredLines;

    public static CoverageCount Of(CoverageFile f) => new(f.CoveredLines, f.Lines.Count, f.Branches.Sum(b => b.Covered), f.Branches.Sum(b => b.Total));

    public static CoverageCount operator +(CoverageCount a, CoverageCount b) =>
        new(a.CoveredLines + b.CoveredLines, a.Lines + b.Lines, a.CoveredBranches + b.CoveredBranches, a.Branches + b.Branches);

    /// <summary>"75.1%", or "n/a" when there is nothing to cover (never a made-up 0% or 100%).</summary>
    public static string Percent(int covered, int total) =>
        total <= 0 ? "n/a" : (Math.Floor(1000.0 * covered / total) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "%";
}

/// <summary>What every coverage answer says about its measurement, so a number is never read without its age and test outcome.</summary>
public sealed record CoverageRunInfo(DateTimeOffset MeasuredAt, TimeSpan Age, string? Project, string? Filter, string Collector, CoverageTestOutcome Tests);

public sealed record ProjectCoverage(string Project, int Files, CoverageCount Count);

public sealed record FileCoverage(string Path, CoverageCount Count, SourceState State);

/// <summary>
/// Totals, the per-project table and the files with the most uncovered lines. <paramref name="Scope"/> is the path the summary was
/// limited to (null = everything measured). <paramref name="ChangedFiles"/> counts files of the scope whose content is no longer the
/// measured one: their numbers describe the old content.
/// </summary>
public sealed record CoverageSummary(CoverageRunInfo Run, string? Scope, int Files, CoverageCount Total, IReadOnlyList<ProjectCoverage> Projects,
    IReadOnlyList<FileCoverage> TopFiles, int OmittedFiles, int ChangedFiles);

/// <summary>A line whose branch conditions were only partly taken.</summary>
public readonly record struct PartialBranch(int Line, int Covered, int Total);

/// <summary>Pure calculations over a stored result: summaries and line ranges.</summary>
public static class CoverageAnalysis
{
    public const int DefaultTopFiles = 15;
    /// <summary>Two uncovered lines belong to one range when no covered line and at most this many other lines lie between them.</summary>
    public const int MaxRangeGap = 5;

    public static CoverageRunInfo Info(CoverageData data, DateTimeOffset now) =>
        new(data.MeasuredAt, now > data.MeasuredAt ? now - data.MeasuredAt : TimeSpan.Zero, data.Project, data.Filter, data.Collector, data.Tests);

    public static CoverageSummary Summarize(CoverageData data, IReadOnlyList<CoverageFile> files, string? scope, DateTimeOffset now,
        Func<CoverageFile, SourceState>? state = null, int top = DefaultTopFiles)
    {
        var total = default(CoverageCount);
        var changed = 0;
        var rows = new List<FileCoverage>(files.Count);
        foreach (var f in files)
        {
            var count = CoverageCount.Of(f);
            var s = state?.Invoke(f) ?? SourceState.Unchanged;
            if (s != SourceState.Unchanged) changed++;
            total += count;
            rows.Add(new FileCoverage(f.Path, count, s));
        }
        var projects = files.GroupBy(f => f.Project, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ProjectCoverage(g.Key, g.Count(), g.Aggregate(default(CoverageCount), (sum, f) => sum + CoverageCount.Of(f)))).ToList();
        var withGaps = rows.Where(r => r.Count.UncoveredLines > 0)
            .OrderByDescending(r => r.Count.UncoveredLines).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
        var shown = withGaps.Take(Math.Max(0, top)).ToList();
        return new CoverageSummary(Info(data, now), scope, files.Count, total, projects, shown, withGaps.Count - shown.Count, changed);
    }

    /// <summary>
    /// Compresses line numbers into "115-140, 152". Lines of <paramref name="selected"/> join into one range across blank lines,
    /// comments and braces (lines without a sequence point), but never across a line of <paramref name="breakers"/> (covered code) and
    /// never across more than <see cref="MaxRangeGap"/> lines.
    /// </summary>
    public static string Ranges(IEnumerable<int> selected, IEnumerable<int>? breakers = null, int maxRanges = int.MaxValue)
    {
        var lines = selected.Distinct().Order().ToList();
        if (lines.Count == 0) return "";
        var stops = breakers?.Distinct().Order().ToList() ?? [];
        var sb = new StringBuilder();
        var written = 0;
        var omitted = 0;
        var stop = 0;
        for (var i = 0; i < lines.Count;)
        {
            var start = lines[i];
            var end = start;
            var j = i + 1;
            for (; j < lines.Count; j++)
            {
                var next = lines[j];
                if (next - end - 1 > MaxRangeGap) break;
                while (stop < stops.Count && stops[stop] <= end) stop++;
                if (stop < stops.Count && stops[stop] < next) break;
                end = next;
            }
            if (written < maxRanges)
            {
                if (written++ > 0) sb.Append(", ");
                sb.Append(start.ToString(CultureInfo.InvariantCulture));
                if (end > start) sb.Append('-').Append(end.ToString(CultureInfo.InvariantCulture));
            }
            else omitted++;
            i = j;
        }
        if (omitted > 0) sb.Append(CultureInfo.InvariantCulture, $", ... ({omitted} more range(s))");
        return sb.ToString();
    }

    public static IReadOnlyList<PartialBranch> PartialBranches(CoverageFile f) =>
        f.Branches.Where(b => b.Covered < b.Total).Select(b => new PartialBranch(b.Line, b.Covered, b.Total)).ToList();

    /// <summary>"3 minutes ago", "2 days ago": the age every coverage answer states.</summary>
    public static string Age(TimeSpan age) =>
        age < TimeSpan.FromMinutes(1) ? "just now"
        : age < TimeSpan.FromHours(1) ? Plural((int)age.TotalMinutes, "minute")
        : age < TimeSpan.FromDays(1) ? Plural((int)age.TotalHours, "hour")
        : Plural((int)age.TotalDays, "day");

    private static string Plural(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
}

/// <summary>One declared member with the coverage of the lines inside its span.</summary>
public sealed record CoverageGap(string Path, string Name, string Kind, int StartLine, int EndLine, int Lines, int UncoveredLines, int PartialBranches);

/// <summary>Maps the declarations of a file (an outline with line spans) onto its coverage: which members are not, or only partly, covered.</summary>
public static class CoverageGaps
{
    private static readonly HashSet<string> MemberKinds = new(StringComparer.Ordinal) { "Method", "Constructor", "Property", "Indexer", "Operator", "Event" };
    private static readonly HashSet<string> TypeKinds = new(StringComparer.Ordinal) { "Class", "Struct", "Record", "RecordStruct", "Interface" };

    /// <summary>
    /// Members (methods, constructors, properties, indexers, operators, event accessors) with at least one uncovered line or partly
    /// covered branch, named "Namespace.Type.Member(params)". Lines of a type outside its members (field initializers, a primary
    /// constructor) are reported once per type as kind "Type". Nodes without an end line are skipped: their extent is unknown.
    /// </summary>
    public static IReadOnlyList<CoverageGap> Find(CoverageFile file, IReadOnlyList<OutlineNode> outline)
    {
        var gaps = new List<CoverageGap>();
        foreach (var node in outline) Walk(node, "", file, gaps);
        return gaps;
    }

    private static void Walk(OutlineNode node, string prefix, CoverageFile file, List<CoverageGap> gaps)
    {
        var name = prefix.Length == 0 ? node.Name : prefix + "." + node.Name;
        if (node.Kind == "Namespace") { foreach (var child in node.Children) Walk(child, name, file, gaps); return; }
        if (node.EndLine < node.Line) return;
        if (MemberKinds.Contains(node.Kind)) { Add(node, name, file, gaps, []); return; }
        if (!TypeKinds.Contains(node.Kind)) return;

        foreach (var child in node.Children) Walk(child, name, file, gaps);
        // What is left of the type after its members and nested types: initializers and primary-constructor code.
        var inner = node.Children.Where(c => c.EndLine >= c.Line && (MemberKinds.Contains(c.Kind) || TypeKinds.Contains(c.Kind))).Select(c => (c.Line, c.EndLine)).ToList();
        Add(node with { Kind = "Type" }, name, file, gaps, inner);
    }

    private static void Add(OutlineNode node, string name, CoverageFile file, List<CoverageGap> gaps, List<(int Start, int End)> excluded)
    {
        bool Inside(int line) => line >= node.Line && line <= node.EndLine && !excluded.Any(x => line >= x.Start && line <= x.End);
        int lines = 0, uncovered = 0;
        foreach (var l in file.Lines)
        {
            if (!Inside(l.Line)) continue;
            lines++;
            if (l.Hits == 0) uncovered++;
        }
        var partial = file.Branches.Count(b => b.Covered < b.Total && Inside(b.Line));
        if (uncovered > 0 || partial > 0) gaps.Add(new CoverageGap(file.Path, name, node.Kind, node.Line, node.EndLine, lines, uncovered, partial));
    }
}
