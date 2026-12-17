using System.Text;
using Ass.Application.Abstractions;

namespace Ass.Agent.Tools;

/// <summary>Bounded plain-text rendering of project info and the dependency graph.</summary>
internal static class ProjectToolOutput
{
    public static string Info(IReadOnlyList<ProjectDescription> projects)
    {
        var sb = new StringBuilder();
        foreach (var p in projects)
        {
            sb.AppendLine($"{p.Name} ({p.Path})");
            sb.AppendLine($"  sdk: {p.Sdk}; target frameworks: {Join(p.TargetFrameworks)}; output type: {p.OutputType ?? "Library (default)"}");
            sb.AppendLine($"  LangVersion: {p.LangVersion ?? "(default)"}; Nullable: {p.Nullable ?? "(not set)"}; ImplicitUsings: {p.ImplicitUsings ?? "(not set)"}; test project: {(p.IsTestProject ? "yes" : "no")}; central package management: {(p.ManagePackagesCentrally ? "yes" : "no")}");
            sb.AppendLine("  project references: " + (p.ProjectReferences.Count == 0 ? "(none)" : string.Join(", ", p.ProjectReferences)));
            if (p.PackageReferences.Count == 0) sb.AppendLine("  package references: (none)");
            else
            {
                sb.AppendLine("  package references:");
                foreach (var r in p.PackageReferences) sb.AppendLine($"    {r.Id} {r.Version ?? "(no version)"}{(r.CentrallyManaged ? " (central)" : "")}");
            }
            foreach (var n in p.Notes) sb.AppendLine("  note: " + n);
        }
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Graph(DependencyGraph g)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Projects: {g.Projects.Count}, references: {g.Edges.Count}");
        foreach (var p in g.Projects)
        {
            var to = g.Edges.Where(e => e.From == p).Select(e => e.To).Order(StringComparer.Ordinal).ToList();
            sb.AppendLine($"{p} -> {(to.Count == 0 ? "(none)" : string.Join(", ", to))}");
        }
        sb.AppendLine();
        sb.AppendLine(g.Cycles.Count == 0 ? "Cycles: none" : "Cycles:");
        foreach (var c in g.Cycles) sb.AppendLine("  CYCLE: " + string.Join(" <-> ", c));
        if (g.LayerFindings.Count > 0) { sb.AppendLine("Layer findings:"); foreach (var f in g.LayerFindings) sb.AppendLine("  " + f); }
        if (g.NamespaceUses.Count > 0)
        {
            sb.AppendLine("Namespace uses across projects (from using directives):");
            foreach (var u in g.NamespaceUses)
                sb.AppendLine($"  {u.FromProject}:{(u.FromNamespace.Length == 0 ? "(global)" : u.FromNamespace)} -> {u.ToProject}:{u.ToNamespace}");
        }
        foreach (var n in g.Notes) sb.AppendLine("note: " + n);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    private static string Join(IReadOnlyList<string> l) => l.Count == 0 ? "(none)" : string.Join(", ", l);
}
