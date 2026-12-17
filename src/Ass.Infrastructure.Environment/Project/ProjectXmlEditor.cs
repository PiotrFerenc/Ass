using System.Text;
using System.Xml;
using System.Xml.Linq;
using Ass.Application.Abstractions;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>Applies structured edits to an MSBuild XML file while keeping the existing formatting (indentation, line endings, BOM, comments).</summary>
internal static class ProjectXmlEditor
{
    public static Result<string> Apply(string originalText, bool crlf, string fileName, IReadOnlyList<ProjectEditOperation> ops, out IReadOnlyList<string> summary)
    {
        var log = new List<string>();
        summary = log;
        XDocument doc;
        try { doc = XDocument.Parse(originalText.Replace("\r\n", "\n"), LoadOptions.PreserveWhitespace); }
        catch (XmlException ex) { return Result<string>.Fail("project.invalid_xml", $"'{fileName}' is not valid XML: {ex.Message}"); }
        var root = doc.Root;
        if (root is null || root.Name.LocalName != "Project") return Result<string>.Fail("project.invalid_xml", $"'{fileName}' is not an MSBuild project file (root element must be <Project>).");

        var isPackagesProps = fileName.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase);
        foreach (var op in ops)
        {
            var err = Execute(root, op, isPackagesProps, log);
            if (err is not null) return Result<string>.Fail("project.edit_failed", $"{op.Op} '{op.Name}': {err}");
        }
        return Serialize(doc, crlf);
    }

    private static string? Execute(XElement root, ProjectEditOperation op, bool packagesProps, List<string> log)
    {
        var ns = root.Name.Namespace;
        switch (op.Op)
        {
            case "set_property":
            {
                if (!IsXmlName(op.Name)) return "invalid property name.";
                var existing = Elements(root, "PropertyGroup").Where(g => g.Attribute("Condition") is null)
                    .SelectMany(g => g.Elements()).LastOrDefault(e => e.Name.LocalName == op.Name && e.Attribute("Condition") is null);
                if (existing is not null)
                {
                    if (existing.Value == op.Value) { log.Add($"{op.Name} already '{op.Value}'"); return null; }
                    existing.Value = op.Value!;
                    log.Add($"set {op.Name}={op.Value}");
                    return null;
                }
                var group = Elements(root, "PropertyGroup").FirstOrDefault(g => g.Attribute("Condition") is null) ?? AddGroup(root, "PropertyGroup", first: true);
                AddChild(group, new XElement(ns + op.Name, op.Value));
                log.Add($"added {op.Name}={op.Value}");
                return null;
            }
            case "add_package_reference":
            {
                var item = packagesProps ? "PackageVersion" : "PackageReference";
                if (FindItem(root, item, op.Name) is { } dup)
                {
                    var current = dup.Attribute("Version")?.Value ?? dup.Element(ns + "Version")?.Value;
                    if (op.Value is null || current == op.Value) { log.Add($"{item} {op.Name} already present"); return null; }
                    if (dup.Attribute("Version") is { } va) va.Value = op.Value; else if (dup.Element(ns + "Version") is { } ve) ve.Value = op.Value; else dup.SetAttributeValue("Version", op.Value);
                    log.Add($"updated {op.Name} {current} -> {op.Value}");
                    return null;
                }
                if (packagesProps && string.IsNullOrWhiteSpace(op.Value)) return "a version (value) is required in Directory.Packages.props.";
                var el = new XElement(ns + item, new XAttribute("Include", op.Name));
                if (!string.IsNullOrWhiteSpace(op.Value)) el.SetAttributeValue("Version", op.Value);
                AddItem(root, item, el);
                log.Add($"added {item} {op.Name}{(op.Value is null ? "" : " " + op.Value)}");
                return null;
            }
            case "remove_package_reference":
                return Remove(root, packagesProps ? "PackageVersion" : "PackageReference", op.Name, log);
            case "add_project_reference":
            {
                var path = op.Value!.Replace('/', '\\');
                if (FindItem(root, "ProjectReference", path, normalize: true) is not null) { log.Add($"ProjectReference {op.Value} already present"); return null; }
                AddItem(root, "ProjectReference", new XElement(ns + "ProjectReference", new XAttribute("Include", path)));
                log.Add($"added ProjectReference {path}");
                return null;
            }
            case "remove_project_reference":
                return Remove(root, "ProjectReference", op.Value!, log, normalize: true);
            case "add_item":
            {
                if (!IsXmlName(op.Name)) return "invalid item type.";
                var include = op.Value ?? op.Include!;
                if (FindItem(root, op.Name, include) is not null) { log.Add($"{op.Name} {include} already present"); return null; }
                AddItem(root, op.Name, new XElement(ns + op.Name, new XAttribute("Include", include)));
                log.Add($"added {op.Name} {include}");
                return null;
            }
            case "remove_item":
                return Remove(root, op.Name, op.Value ?? op.Include!, log);
            default:
                return "unsupported operation.";
        }
    }

    private static bool IsXmlName(string s) => XmlConvert.IsStartNCNameChar(s[0]) && s.All(XmlConvert.IsNCNameChar);

    private static IEnumerable<XElement> Elements(XElement parent, string local) => parent.Elements().Where(e => e.Name.LocalName == local);

    private static string Norm(string s) => s.Replace('\\', '/').Trim();

    private static XElement? FindItem(XElement root, string itemType, string include, bool normalize = false) =>
        Elements(root, "ItemGroup").SelectMany(g => g.Elements()).FirstOrDefault(e =>
            e.Name.LocalName == itemType && e.Attribute("Include") is { } a &&
            (normalize ? string.Equals(Norm(a.Value), Norm(include), StringComparison.OrdinalIgnoreCase) : string.Equals(a.Value, include, StringComparison.OrdinalIgnoreCase)));

    private static string? Remove(XElement root, string itemType, string include, List<string> log, bool normalize = false)
    {
        var el = FindItem(root, itemType, include, normalize);
        if (el is null) return $"no {itemType} '{include}' found.";
        var parent = el.Parent!;
        RemoveWithIndent(el);
        if (!parent.Elements().Any() && parent.Name.LocalName == "ItemGroup") RemoveWithIndent(parent);
        log.Add($"removed {itemType} {include}");
        return null;
    }

    private static void RemoveWithIndent(XElement el)
    {
        if (el.PreviousNode is XText { Value: var v } prev && string.IsNullOrWhiteSpace(v)) prev.Remove();
        el.Remove();
    }

    /// <summary>Adds the item into an existing unconditioned ItemGroup that already holds items of the same type, otherwise a new group.</summary>
    private static void AddItem(XElement root, string itemType, XElement item)
    {
        var group = Elements(root, "ItemGroup").LastOrDefault(g => g.Attribute("Condition") is null && g.Elements().Any(e => e.Name.LocalName == itemType))
                    ?? AddGroup(root, "ItemGroup", first: false);
        AddChild(group, item);
    }

    private static XElement AddGroup(XElement root, string name, bool first)
    {
        var group = new XElement(root.Name.Namespace + name);
        var siblings = root.Elements().ToList();
        if (first && siblings.Count > 0)
        {
            var anchor = siblings[0];
            var indent = IndentOf(anchor);
            anchor.AddBeforeSelf(group, new XText("\n\n" + indent));
            return group;
        }
        AddChild(root, group, blankLineBefore: siblings.Count > 0);
        return group;
    }

    private static string IndentOf(XElement el) =>
        el.PreviousNode is XText { Value: var v } && v.LastIndexOf('\n') is var i and >= 0 ? v[(i + 1)..] : "";

    private static void AddChild(XElement parent, XElement child, bool blankLineBefore = false)
    {
        var last = parent.Elements().LastOrDefault();
        var parentIndent = IndentOf(parent);
        var childIndent = last is not null ? IndentOf(last) : parentIndent + "  ";
        if (parent.Parent is null && last is null) childIndent = "  ";
        var lead = (blankLineBefore ? "\n\n" : "\n") + childIndent;
        if (last is not null)
        {
            last.AddAfterSelf(new XText(lead), child);
            return;
        }
        parent.RemoveNodes();
        parent.Add(new XText("\n" + childIndent), child, new XText("\n" + parentIndent));
    }

    private static Result<string> Serialize(XDocument doc, bool crlf)
    {
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings { OmitXmlDeclaration = doc.Declaration is null, Indent = false, NewLineHandling = NewLineHandling.None, Encoding = new UTF8Encoding(false) };
        using (var w = new StringWriterUtf8(sb))
        using (var xw = XmlWriter.Create(w, settings)) doc.Save(xw);
        var text = sb.ToString();
        return crlf ? text.Replace("\n", "\r\n") : text;
    }

    private sealed class StringWriterUtf8(StringBuilder sb) : StringWriter(sb) { public override Encoding Encoding => new UTF8Encoding(false); }
}
