namespace Ass.Application.Common;

/// <summary>
/// The one rule for "this source file is generated, not written by a person": build output (obj/, bin/), *.g.cs, *.g.i.cs and
/// *.Designer.cs. Shared by the repository map and the coverage tools, so both leave out the same files.
/// </summary>
public static class GeneratedCode
{
    /// <summary>True for a path (absolute or workspace-relative, either separator) that names generated code.</summary>
    public static bool IsGenerated(string path)
    {
        // The leading '/' lets a relative path that starts with the directory ("obj/x.cs") match like an absolute one.
        var p = "/" + path.Replace('\\', '/');
        return p.Contains("/obj/", StringComparison.Ordinal) || p.Contains("/bin/", StringComparison.Ordinal)
            || p.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase);
    }
}
