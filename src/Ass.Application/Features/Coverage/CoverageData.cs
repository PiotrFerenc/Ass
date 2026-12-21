using System.Globalization;
using System.Text;
using System.Text.Json;
using Ass.Application.Abstractions;
using Ass.Domain.Common;

namespace Ass.Application.Features.Coverage;

/// <summary>A line with a sequence point and how often the tests executed it.</summary>
public readonly record struct LineHit(int Line, int Hits);

/// <summary>A line with branch conditions: <paramref name="Covered"/> of <paramref name="Total"/> were taken.</summary>
public readonly record struct BranchPoint(int Line, int Covered, int Total);

/// <summary>
/// Coverage of one source file. <paramref name="Path"/> is workspace-relative with forward slashes; <paramref name="Project"/> is the
/// workspace-relative project file that owns it ("" when no project directory contains it). Lines and branches are sorted by line.
/// </summary>
public sealed record CoverageFile(string Path, string Project, SourceStamp Stamp, IReadOnlyList<LineHit> Lines, IReadOnlyList<BranchPoint> Branches)
{
    public int CoveredLines => Lines.Count(l => l.Hits > 0);
    public int UncoveredLines => Lines.Count - CoveredLines;
}

/// <summary>How the test run that produced a measurement ended. Coverage of a failed run is still reported, but never as if the tests had passed.</summary>
public sealed record CoverageTestOutcome(bool Succeeded, bool TimedOut, int Passed, int Failed, int Skipped, int Total);

/// <summary>
/// The stored result of one <c>coverage_run</c>: when and how it was measured and the merged line and branch data of every source
/// file of the workspace that is neither generated nor part of a test project.
/// </summary>
public sealed record CoverageData(DateTimeOffset MeasuredAt, string? Project, string? Filter, string Collector, string ToolVersion,
    CoverageTestOutcome Tests, IReadOnlyList<CoverageFile> Files);

/// <summary>
/// The stored result as one compact JSON document (<c>.ass/coverage/coverage.json</c>):
/// <code>
/// {"version":1,"tool":"1.0.0","measuredAt":"2026-12-21T10:00:00.0000000+00:00","project":null,"filter":null,"collector":"coverlet",
///  "tests":{"succeeded":true,"timedOut":false,"passed":10,"failed":0,"skipped":0,"total":10},
///  "files":[{"path":"src/A/B.cs","project":"src/A/A.csproj","length":812,"modified":638700000000000000,"hash":"9F..",
///            "lines":[4,700,6,0],"branches":[25,1,2]}]}
/// </code>
/// "lines" is a flat list of (line, hits) pairs, "branches" of (line, covered, total) triples.
/// </summary>
public static class CoverageSerializer
{
    public const int Version = 1;
    /// <summary>A stored result is written by this program, so anything bigger than this is not ours.</summary>
    public const int MaxChars = 128 * 1024 * 1024;

    public static string Serialize(CoverageData data)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            w.WriteString("tool", data.ToolVersion);
            w.WriteString("measuredAt", data.MeasuredAt.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("project", data.Project);
            w.WriteString("filter", data.Filter);
            w.WriteString("collector", data.Collector);
            w.WriteStartObject("tests");
            w.WriteBoolean("succeeded", data.Tests.Succeeded);
            w.WriteBoolean("timedOut", data.Tests.TimedOut);
            w.WriteNumber("passed", data.Tests.Passed);
            w.WriteNumber("failed", data.Tests.Failed);
            w.WriteNumber("skipped", data.Tests.Skipped);
            w.WriteNumber("total", data.Tests.Total);
            w.WriteEndObject();
            w.WriteStartArray("files");
            foreach (var f in data.Files)
            {
                w.WriteStartObject();
                w.WriteString("path", f.Path);
                w.WriteString("project", f.Project);
                w.WriteNumber("length", f.Stamp.Length);
                w.WriteNumber("modified", f.Stamp.ModifiedTicks);
                w.WriteString("hash", f.Stamp.Hash);
                w.WriteStartArray("lines");
                foreach (var l in f.Lines) { w.WriteNumberValue(l.Line); w.WriteNumberValue(l.Hits); }
                w.WriteEndArray();
                w.WriteStartArray("branches");
                foreach (var b in f.Branches) { w.WriteNumberValue(b.Line); w.WriteNumberValue(b.Covered); w.WriteNumberValue(b.Total); }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>
    /// Reads a stored result. Strict about the shape (a damaged file must not turn into wrong numbers): anything unexpected fails with
    /// "coverage.store_invalid", a newer format with "coverage.store_version"; both tell the caller to measure again.
    /// </summary>
    public static Result<CoverageData> Deserialize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Invalid("it is empty");
        if (text.Length > MaxChars) return Invalid("it is too large");
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Invalid("it is not a JSON object");
            if (!root.TryGetProperty("version", out var v) || !v.TryGetInt32(out var version)) return Invalid("it has no version");
            if (version != Version)
                return Result<CoverageData>.Fail("coverage.store_version", $"The stored coverage result has format version {version}; this program reads version {Version}. Call coverage_run to measure again.");

            var tests = root.GetProperty("tests");
            var outcome = new CoverageTestOutcome(tests.GetProperty("succeeded").GetBoolean(), tests.GetProperty("timedOut").GetBoolean(),
                tests.GetProperty("passed").GetInt32(), tests.GetProperty("failed").GetInt32(), tests.GetProperty("skipped").GetInt32(), tests.GetProperty("total").GetInt32());
            var files = new List<CoverageFile>();
            foreach (var f in root.GetProperty("files").EnumerateArray())
            {
                var path = f.GetProperty("path").GetString();
                var hash = f.GetProperty("hash").GetString();
                if (string.IsNullOrEmpty(path) || hash is null) return Invalid("a file entry has no path or hash");
                var rawLines = f.GetProperty("lines");
                var rawBranches = f.GetProperty("branches");
                if (rawLines.GetArrayLength() % 2 != 0 || rawBranches.GetArrayLength() % 3 != 0) return Invalid($"the data of '{path}' is incomplete");
                var lines = new List<LineHit>(rawLines.GetArrayLength() / 2);
                using (var e = rawLines.EnumerateArray())
                    while (e.MoveNext()) { var line = e.Current.GetInt32(); e.MoveNext(); lines.Add(new LineHit(line, e.Current.GetInt32())); }
                var branches = new List<BranchPoint>(rawBranches.GetArrayLength() / 3);
                using (var e = rawBranches.EnumerateArray())
                    while (e.MoveNext())
                    {
                        var line = e.Current.GetInt32(); e.MoveNext();
                        var covered = e.Current.GetInt32(); e.MoveNext();
                        branches.Add(new BranchPoint(line, covered, e.Current.GetInt32()));
                    }
                files.Add(new CoverageFile(path, f.GetProperty("project").GetString() ?? "",
                    new SourceStamp(f.GetProperty("length").GetInt64(), f.GetProperty("modified").GetInt64(), hash), lines, branches));
            }
            if (!DateTimeOffset.TryParse(root.GetProperty("measuredAt").GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var measuredAt))
                return Invalid("it has no measurement time");
            return new CoverageData(measuredAt, root.GetProperty("project").GetString(), root.GetProperty("filter").GetString(),
                root.GetProperty("collector").GetString() ?? "", root.GetProperty("tool").GetString() ?? "", outcome, files);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Invalid("it cannot be read");
        }
    }

    private static Result<CoverageData> Invalid(string why) =>
        Result<CoverageData>.Fail("coverage.store_invalid", $"The stored coverage result is unusable ({why}). Call coverage_run to measure again.");
}
