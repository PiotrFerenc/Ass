using System.Globalization;
using System.Xml;
using Ass.Application.Common;
using Ass.Domain.Common;

namespace Ass.Application.Features.Coverage;

/// <summary>Merged line and branch data of one source file, before it is fingerprinted and assigned to a project.</summary>
public sealed record MergedFile(string Path, IReadOnlyList<LineHit> Lines, IReadOnlyList<BranchPoint> Branches);

/// <summary>
/// Reads Cobertura reports (coverlet's "XPlat Code Coverage" and Microsoft's "Code Coverage;Format=Cobertura" write the same
/// elements) and merges them per source file and line: several test projects exercise the same code, so a line keeps its highest hit
/// count and a branch line its best "covered of total". Pure: the only input besides the streams is the workspace root and an
/// optional file-exists probe used to choose between several <c>&lt;source&gt;</c> roots.
/// <para>
/// Reports are streamed (they reach tens of megabytes), DTDs are refused, and a report over <see cref="MaxReportBytes"/> is rejected
/// with a clear error. A <c>filename</c> is absolute or relative to a source root and may point anywhere: only files inside the
/// workspace that are not generated code (<see cref="GeneratedCode"/>) are kept.
/// </para>
/// </summary>
public sealed class CoberturaMerger(string workspaceRoot, Func<string, bool>? fileExists = null)
{
    public const long MaxReportBytes = 256L * 1024 * 1024;
    public const int MaxFiles = 50_000;
    private const int MaxLineNumber = 10_000_000;

    private sealed class Accumulator
    {
        public readonly SortedDictionary<int, int> Lines = [];
        public readonly SortedDictionary<int, (int Covered, int Total)> Branches = [];
    }

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
    private readonly Dictionary<string, Accumulator> _files = new(StringComparer.Ordinal);
    // filename attribute -> resolved workspace path (null = dropped); a report repeats the same filename for every class of a file.
    private readonly Dictionary<string, string?> _resolved = new(StringComparer.Ordinal);

    /// <summary>Reports merged so far.</summary>
    public int Reports { get; private set; }

    /// <summary>Classes whose file was dropped because it lies outside the workspace or is generated code.</summary>
    public int DroppedClasses { get; private set; }

    /// <summary>
    /// Merges one report. <paramref name="length"/> is its size when known (checked before anything is read). On failure nothing of
    /// this report is kept: a half-read report would under-count silently.
    /// </summary>
    public Result Add(Stream report, long? length = null, string name = "report", CancellationToken ct = default)
    {
        if (length > MaxReportBytes)
            return Result.Fail("coverage.report_too_large", $"The coverage report '{name}' has {length} bytes; the limit is {MaxReportBytes}. Measure one test project at a time (coverage_run with 'project').");

        var staged = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = MaxReportBytes,
            CloseInput = false,
        };
        try
        {
            using var xml = XmlReader.Create(report, settings);
            var sources = new List<string>();
            var sawRoot = false;
            Accumulator? current = null;
            var localResolved = new Dictionary<string, string?>(StringComparer.Ordinal);
            var dropped = 0;
            var nodes = 0;
            while (xml.Read())
            {
                if ((++nodes & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (!sawRoot)
                {
                    if (xml.LocalName != "coverage") return Result.Fail("coverage.invalid_report", $"'{name}' is not a Cobertura report (root element '{xml.LocalName}').");
                    sawRoot = true;
                    continue;
                }
                switch (xml.LocalName)
                {
                    case "source":
                        // Read by hand: ReadElementContentAsString would leave the reader on the NEXT node, which the loop then skips.
                        if (!xml.IsEmptyElement && xml.Read() && xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA && xml.Value.Trim() is { Length: > 0 } source)
                            sources.Add(source);
                        break;
                    case "class":
                        current = null;
                        var filename = xml.GetAttribute("filename");
                        if (string.IsNullOrWhiteSpace(filename)) break;
                        if (!localResolved.TryGetValue(filename, out var path) && !_resolved.TryGetValue(filename, out path))
                            path = ResolvePath(filename, sources, _root, fileExists);
                        localResolved[filename] = path;
                        if (path is null) { dropped++; break; }
                        if (!staged.TryGetValue(path, out current))
                        {
                            if (_files.Count + staged.Count >= MaxFiles && !_files.ContainsKey(path)) { current = null; dropped++; break; }
                            staged[path] = current = new Accumulator();
                        }
                        break;
                    case "line" when current is not null:
                        if (!int.TryParse(xml.GetAttribute("number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is <= 0 or > MaxLineNumber) break;
                        var hits = long.TryParse(xml.GetAttribute("hits"), NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? (int)Math.Min(h, int.MaxValue) : 0;
                        current.Lines[number] = Math.Max(current.Lines.GetValueOrDefault(number), hits);
                        if (ParseCondition(xml.GetAttribute("condition-coverage")) is { } c)
                        {
                            var before = current.Branches.GetValueOrDefault(number);
                            var total = Math.Max(before.Total, c.Total);
                            current.Branches[number] = (Math.Min(total, Math.Max(before.Covered, c.Covered)), total);
                        }
                        break;
                }
            }
            if (!sawRoot) return Result.Fail("coverage.invalid_report", $"'{name}' is empty.");

            foreach (var (path, acc) in staged)
            {
                if (!_files.TryGetValue(path, out var into)) { _files[path] = acc; continue; }
                foreach (var (line, hits) in acc.Lines) into.Lines[line] = Math.Max(into.Lines.GetValueOrDefault(line), hits);
                foreach (var (line, b) in acc.Branches)
                {
                    var before = into.Branches.GetValueOrDefault(line);
                    var total = Math.Max(before.Total, b.Total);
                    into.Branches[line] = (Math.Min(total, Math.Max(before.Covered, b.Covered)), total);
                }
            }
            foreach (var (filename, path) in localResolved) _resolved[filename] = path;
            DroppedClasses += dropped;
            Reports++;
            return Result.Ok();
        }
        catch (XmlException ex)
        {
            return Result.Fail("coverage.invalid_report", $"The coverage report '{name}' is not readable XML (line {ex.LineNumber}): {ex.Message}");
        }
    }

    /// <summary>The merged files, ordered by path; files without a single line are left out.</summary>
    public IReadOnlyList<MergedFile> Build() =>
        _files.Where(kv => kv.Value.Lines.Count > 0).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new MergedFile(kv.Key,
                kv.Value.Lines.Select(l => new LineHit(l.Key, l.Value)).ToList(),
                kv.Value.Branches.Select(b => new BranchPoint(b.Key, b.Value.Covered, b.Value.Total)).ToList()))
            .ToList();

    /// <summary>"50% (1/2)" gives (1, 2); anything else gives null.</summary>
    internal static (int Covered, int Total)? ParseCondition(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var open = text.IndexOf('(');
        var slash = text.IndexOf('/', open + 1);
        var close = text.IndexOf(')', slash + 1);
        if (open < 0 || slash < 0 || close < 0) return null;
        if (!int.TryParse(text.AsSpan(open + 1, slash - open - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var covered)
            || !int.TryParse(text.AsSpan(slash + 1, close - slash - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var total)) return null;
        return total <= 0 ? null : (Math.Min(covered, total), total);
    }

    /// <summary>
    /// The workspace-relative path (forward slashes) a Cobertura <c>filename</c> stands for, or null when it must be dropped: it lies
    /// outside <paramref name="root"/> (shared code, SDK sources) or names generated code. A relative name is tried against every
    /// source root; the first candidate inside the workspace that exists wins, otherwise the first one inside the workspace.
    /// </summary>
    internal static string? ResolvePath(string filename, IReadOnlyList<string> sources, string root, Func<string, bool>? exists)
    {
        if (filename.Contains('\0')) return null;
        var name = filename.Replace('\\', Path.DirectorySeparatorChar);
        IEnumerable<string> candidates = Path.IsPathRooted(name) ? [name]
            : sources.Count == 0 ? [Path.Combine(root, name)]
            : sources.Select(s => Path.Combine(s.Replace('\\', Path.DirectorySeparatorChar), name));
        string? firstInside = null;
        foreach (var candidate in candidates)
        {
            string full;
            try { full = Path.GetFullPath(candidate); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            firstInside ??= full;
            if (exists is null || exists(full)) { firstInside = full; break; }
        }
        if (firstInside is null) return null;
        var relative = firstInside[(root.Length + 1)..].Replace('\\', '/');
        return GeneratedCode.IsGenerated(relative) ? null : relative;
    }
}
