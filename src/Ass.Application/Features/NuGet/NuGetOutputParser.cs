using System.Text.Json;

namespace Ass.Application.Features.NuGet;

public sealed record PackageSearchHit(string Id, string LatestVersion, long? Downloads, string? Description, string? Owners);
public sealed record SearchOutput(IReadOnlyList<PackageSearchHit> Hits, IReadOnlyList<string> Problems);

public sealed record OutdatedPackage(string Project, string Framework, string Id, string Requested, string Resolved, string Latest, bool Transitive);
public sealed record Vulnerability(string Severity, string? AdvisoryUrl);
public sealed record VulnerablePackage(string Project, string Framework, string Id, string Resolved, bool Transitive, IReadOnlyList<Vulnerability> Vulnerabilities);
public sealed record PackageListOutput(IReadOnlyList<OutdatedPackage> Outdated, IReadOnlyList<VulnerablePackage> Vulnerable, IReadOnlyList<string> Problems);

/// <summary>
/// Parses the <c>--format json</c> output of <c>dotnet package search</c> and <c>dotnet list package</c>. Both return null when the text
/// holds no JSON document (e.g. localized error text), so the caller can report the raw tail instead.
/// </summary>
public static class NuGetOutputParser
{
    public static SearchOutput? ParseSearch(string output)
    {
        using var doc = Open(output);
        if (doc is null) return null;
        var hits = new List<PackageSearchHit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var problems = Problems(doc.RootElement);
        if (doc.RootElement.TryGetProperty("searchResult", out var results) && results.ValueKind == JsonValueKind.Array)
            foreach (var source in results.EnumerateArray())
            {
                if (!source.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array) continue;
                foreach (var p in packages.EnumerateArray())
                {
                    var id = Str(p, "id");
                    if (id is null || !seen.Add(id)) continue;
                    long? downloads = p.TryGetProperty("totalDownloads", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out var n) ? n : null;
                    hits.Add(new PackageSearchHit(id, Str(p, "latestVersion") ?? "?", downloads, Str(p, "description"), Str(p, "owners")));
                }
            }
        return new SearchOutput(hits, problems);
    }

    /// <summary>Handles the output of <c>--outdated</c> and of <c>--vulnerable</c>; <paramref name="root"/> makes project paths workspace-relative.</summary>
    public static PackageListOutput? ParseList(string output, string? root)
    {
        using var doc = Open(output);
        if (doc is null) return null;
        var outdated = new List<OutdatedPackage>();
        var vulnerable = new List<VulnerablePackage>();
        var problems = Problems(doc.RootElement);
        if (doc.RootElement.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Array)
            foreach (var project in projects.EnumerateArray())
            {
                var path = Relative(Str(project, "path") ?? "?", root);
                problems.AddRange(Problems(project).Select(p => $"{path}: {p}"));
                if (!project.TryGetProperty("frameworks", out var frameworks) || frameworks.ValueKind != JsonValueKind.Array) continue;
                foreach (var fw in frameworks.EnumerateArray())
                {
                    var name = Str(fw, "framework") ?? "?";
                    foreach (var (key, transitive) in new[] { ("topLevelPackages", false), ("transitivePackages", true) })
                    {
                        if (!fw.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                        foreach (var p in list.EnumerateArray())
                        {
                            var id = Str(p, "id");
                            if (id is null) continue;
                            var resolved = Str(p, "resolvedVersion") ?? "?";
                            if (Str(p, "latestVersion") is { } latest)
                                outdated.Add(new OutdatedPackage(path, name, id, Str(p, "requestedVersion") ?? "", resolved, latest, transitive));
                            if (p.TryGetProperty("vulnerabilities", out var v) && v.ValueKind == JsonValueKind.Array)
                                vulnerable.Add(new VulnerablePackage(path, name, id, resolved, transitive,
                                    v.EnumerateArray().Select(x => new Vulnerability(Str(x, "severity") ?? "Unknown", Str(x, "advisoryurl"))).ToList()));
                        }
                    }
                }
            }
        return new PackageListOutput(outdated, vulnerable, problems);
    }

    private static JsonDocument? Open(string output)
    {
        var start = output.IndexOf('{');
        if (start < 0) return null;
        try
        {
            var doc = JsonDocument.Parse(output[start..], new JsonDocumentOptions { AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static List<string> Problems(JsonElement e)
    {
        var list = new List<string>();
        if (e.TryGetProperty("problems", out var problems) && problems.ValueKind == JsonValueKind.Array)
            foreach (var p in problems.EnumerateArray())
            {
                var text = p.ValueKind == JsonValueKind.String ? p.GetString() : Str(p, "text");
                if (string.IsNullOrWhiteSpace(text)) continue;
                var level = p.ValueKind == JsonValueKind.Object ? Str(p, "level") : null;
                list.Add(level is null ? text.Trim() : $"{level}: {text.Trim()}");
            }
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Relative(string path, string? root)
    {
        var p = path.Replace('\\', '/');
        if (root is null) return p;
        var r = root.Replace('\\', '/').TrimEnd('/') + "/";
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? p[r.Length..] : p;
    }
}
