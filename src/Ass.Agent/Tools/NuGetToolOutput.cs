using System.Text;
using Ass.Application.Features.NuGet;

namespace Ass.Agent.Tools;

/// <summary>Renders NuGet reports as compact model-friendly text.</summary>
internal static class NuGetToolOutput
{
    private const int MaxDescription = 200;

    public static string Search(SearchReport r)
    {
        var sb = new StringBuilder();
        foreach (var p in r.Problems) sb.AppendLine("Note: " + p);
        if (r.Hits.Count == 0) sb.AppendLine("No packages found.");
        foreach (var h in r.Hits)
        {
            sb.Append(h.Id).Append(' ').Append(h.LatestVersion);
            if (h.Downloads is { } d) sb.Append("  (").Append(d.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)).Append(" downloads)");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(h.Description)) sb.AppendLine("    " + Truncate(h.Description));
        }
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Outdated(PackageListReport r)
    {
        var sb = new StringBuilder();
        foreach (var p in r.Problems) sb.AppendLine("Note: " + p);
        sb.AppendLine(r.Outdated.Count == 0 ? "No outdated packages." : $"Outdated packages ({r.Outdated.Count + r.OmittedOutdated}):");
        foreach (var p in r.Outdated)
            sb.AppendLine($"{p.Project} [{p.Framework}] {p.Id}: {p.Resolved} -> {p.Latest}{(p.Transitive ? " (transitive)" : "")}");
        if (r.OmittedOutdated > 0) sb.AppendLine($"[results truncated: {r.OmittedOutdated} more outdated packages omitted]");
        if (r.VulnerabilitiesChecked)
        {
            sb.AppendLine(r.Vulnerable.Count == 0 ? "No known vulnerable packages." : $"Vulnerable packages ({r.Vulnerable.Count + r.OmittedVulnerable}):");
            foreach (var p in r.Vulnerable)
                sb.AppendLine($"{p.Project} [{p.Framework}] {p.Id} {p.Resolved}{(p.Transitive ? " (transitive)" : "")}: "
                    + string.Join("; ", p.Vulnerabilities.Select(v => v.Severity + (v.AdvisoryUrl is null ? "" : " " + v.AdvisoryUrl))));
            if (r.OmittedVulnerable > 0) sb.AppendLine($"[results truncated: {r.OmittedVulnerable} more vulnerable packages omitted]");
        }
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Add(NuGetAddReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Command: " + r.Command);
        sb.AppendLine(r.TimedOut ? "FAILED: the command timed out and was killed."
            : r.Succeeded ? "Package added." : $"FAILED (exit code {r.ExitCode}).");
        if (r.Succeeded && r.Changes.Count == 0) sb.AppendLine("No project file changed (the package may already be referenced at this version).");
        foreach (var c in r.Changes) sb.AppendLine().AppendLine(c.Diff);
        if (r.OutputTail is not null) sb.AppendLine().AppendLine("End of the output:").AppendLine(r.OutputTail);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    private static string Truncate(string s)
    {
        var t = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length <= MaxDescription ? t : t[..MaxDescription] + "...";
    }
}
