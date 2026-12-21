using System.Text;
using Ass.Application.Models;

namespace Ass.Agent.Tools;

internal static partial class ToolOutput
{
    public static string Implementations(IReadOnlyList<SymbolInfo> items) => Lines(items.Select(Symbol), "No implementations or overrides found.");

    public static string CallHierarchy(CallHierarchy h)
    {
        if (h.Entries.Count == 0) return $"{h.Root}: no callers or callees found.";
        var lines = new List<string> { h.Root };
        foreach (var group in h.Entries.GroupBy(e => e.Direction))
        {
            lines.Add($"{(group.Key == "caller" ? "Callers (who calls this)" : "Callees (what this calls)")}:");
            foreach (var e in group)
                // A truncation marker of one direction (depth 0, no location, bracketed text) is printed as it is.
                lines.Add(IsMarker(e) ? e.Symbol : $"{new string(' ', e.Depth * 2)}{e.Symbol} at {Location(e.Location)}");
        }
        // The per-direction markers already say what was cut; the general line is only for results without them.
        if (h.Total > h.Entries.Count && !h.Entries.Any(IsMarker)) lines.Add($"[results truncated: showing {h.Entries.Count} of {h.Total} entries; reduce depth]");
        return Lines(lines, "No callers or callees found.");
    }

    private static bool IsMarker(CallEntry e) => e.Location is null && e.Symbol.StartsWith('[');

    public static string SymbolDetails(SymbolDetails d)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{d.Kind} {d.Name}");
        sb.AppendLine($"Signature: {d.Signature}");
        sb.AppendLine($"Accessibility: {d.Accessibility}");
        if (d.Modifiers.Count > 0) sb.AppendLine($"Modifiers: {string.Join(", ", d.Modifiers)}");
        if (d.Attributes.Count > 0) sb.AppendLine($"Attributes: {string.Join(", ", d.Attributes)}");
        if (!string.IsNullOrEmpty(d.ContainingType)) sb.AppendLine($"Containing type: {d.ContainingType}");
        if (!string.IsNullOrEmpty(d.Namespace)) sb.AppendLine($"Namespace: {d.Namespace}");
        if (!string.IsNullOrEmpty(d.Assembly)) sb.AppendLine($"Assembly: {d.Assembly}");
        sb.AppendLine($"Location: {Location(d.Location)}");
        if (!string.IsNullOrEmpty(d.Summary)) sb.AppendLine($"Summary: {d.Summary}");
        return Bound(sb.ToString().TrimEnd());
    }

    public static string TypeMembers(TypeMembers t)
    {
        var lines = new List<string> { $"{t.Kind} {t.TypeName}{(string.IsNullOrEmpty(t.Assembly) ? "" : " [" + t.Assembly + "]")} ({t.Total} members)" };
        lines.AddRange(t.Members.Select(m => $"  {m.Kind}: {m.Signature}" + (m.DeclaringType != t.TypeName ? $"   (from {m.DeclaringType})" : "")));
        if (t.Total > t.Members.Count) lines.Add($"[results truncated: showing {t.Members.Count} of {t.Total} members]");
        return Lines(lines, "No members.");
    }
}
