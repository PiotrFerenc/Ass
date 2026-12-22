using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.Extensions.Options;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// Confines paths under a root directory. Symlinks (also in parents and for not-yet-existing targets)
/// and '..' are resolved physically before the containment check.
/// </summary>
internal sealed class WorkspaceRoot : IWorkspaceRoot
{
    private const int MaxLinkHops = 40;
    private static readonly string[] ProtectedWriteSegments = [".git", ".ass"];

    /// <summary>The one place under .ass the agent may write: plans and notes saved from plan mode (never state, sessions or memory).</summary>
    public const string PlansDirectory = ".ass/plans";

    private readonly StringComparison _comparison;

    public WorkspaceRoot(IOptions<WorkspaceOptions> options) : this(options.Value.RootPath) { }

    public WorkspaceRoot(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) throw new ArgumentException("Workspace root is required.", nameof(rootPath));
        _comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var real = RealPath(Path.GetFullPath(rootPath), out var error);
        RootPath = real ?? throw new ArgumentException($"Cannot resolve workspace root: {error}", nameof(rootPath));
    }

    public string RootPath { get; }

    public Result<string> Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Result<string>.Fail("path.invalid", "Path is empty.");
        if (path.Contains('\0')) return Result<string>.Fail("path.invalid", "Path contains a NUL character.");

        // Combine with root WITHOUT lexical normalisation: '..' must be applied after symlink resolution.
        var combined = Path.IsPathRooted(path) ? path : Path.Combine(RootPath, path);
        var real = RealPath(combined, out var error);
        if (real is null) return Result<string>.Fail("path.invalid", error ?? "Cannot resolve path.");
        if (!IsInside(real)) return Result<string>.Fail("path.outside_root", $"Path '{path}' is outside the workspace root.");
        return real;
    }

    /// <summary>Like <see cref="Resolve"/> but additionally rejects locations the agent must never modify (.git, .ass).</summary>
    public Result<string> ResolveForWrite(string path)
    {
        var resolved = Resolve(path);
        return resolved.IsFailure ? resolved : RejectProtected(resolved);
    }

    /// <summary>
    /// Like <see cref="ResolveForWrite"/>, but for changing the directory entry itself (move, delete): only the parent directories are
    /// followed through symlinks, so a link is addressed as the link and not as its target. The workspace root itself is rejected.
    /// </summary>
    public Result<string> ResolveEntryForWrite(string path)
    {
        var trimmed = path.TrimEnd('/', Path.DirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        Result<string> resolved;
        if (name.Length == 0 || name is "." or "..") resolved = Resolve(path);
        else
        {
            var parent = Resolve(Path.GetDirectoryName(trimmed) is { Length: > 0 } directory ? directory : ".");
            if (parent.IsFailure) return parent.Error!.Code == "path.outside_root" ? Result<string>.Fail("path.outside_root", $"Path '{path}' is outside the workspace root (or is the root itself).") : parent;
            resolved = Path.Combine(parent.Value, name);
        }
        if (resolved.IsFailure) return resolved;
        return IsSame(resolved.Value, RootPath) ? Result<string>.Fail("path.protected", "The workspace root itself cannot be changed.") : RejectProtected(resolved);
    }

    /// <summary>True for names the agent must never modify at any depth (.git, .ass).</summary>
    public static bool IsProtectedName(string name) => ProtectedWriteSegments.Contains(name, StringComparer.OrdinalIgnoreCase);

    public bool IsSame(string realPath, string otherRealPath) => string.Equals(realPath, otherRealPath, _comparison);

    /// <summary>True when the path lies below the directory (not when it is the directory).</summary>
    public bool IsUnder(string realPath, string realDirectory) => realPath.StartsWith(realDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, _comparison);

    private Result<string> RejectProtected(Result<string> resolved)
    {
        var rel = ToRelative(resolved.Value);
        if (rel.StartsWith(PlansDirectory + "/", _comparison) && !rel.Split('/').Skip(2).Any(seg => seg is ".git" or ".ass")) return resolved;
        foreach (var segment in rel.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var protectedName in ProtectedWriteSegments)
            {
                if (string.Equals(segment, protectedName, _comparison) || segment.TrimEnd('.', ' ').Equals(protectedName, _comparison))
                    return Result<string>.Fail("path.protected", $"Writing to '{protectedName}' is not allowed.");
            }
        }
        return resolved;
    }

    /// <summary>Root-relative path using '/' separators.</summary>
    public string ToRelative(string absolutePath)
    {
        var rel = Path.GetRelativePath(RootPath, absolutePath);
        return rel == "." ? "." : rel.Replace('\\', '/');
    }

    public bool IsInside(string realPath)
    {
        if (string.Equals(realPath, RootPath, _comparison)) return true;
        var prefix = RootPath.EndsWith(Path.DirectorySeparatorChar) ? RootPath : RootPath + Path.DirectorySeparatorChar;
        return realPath.StartsWith(prefix, _comparison);
    }

    /// <summary>Physical canonicalisation. Existing components are followed through symlinks; the non-existing tail is appended as is.</summary>
    private static string? RealPath(string path, out string? error)
    {
        error = null;
        var current = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(current)) { error = "Path is not rooted."; return null; }
        var pending = new Stack<string>();
        PushComponents(pending, path[current.Length..]);
        var hops = 0;
        var missing = false;

        while (pending.Count > 0)
        {
            var comp = pending.Pop();
            if (comp.Length == 0 || comp == ".") continue;
            if (comp == "..")
            {
                current = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } parent
                    ? parent
                    : Path.GetPathRoot(current)!;
                continue;
            }

            var next = Path.Join(current, comp);
            string? target = null;
            if (!missing && !ProbeComponent(next, out target, out missing, out error)) return null;

            if (target is null) { current = next; continue; }

            if (++hops > MaxLinkHops) { error = "Too many symbolic links."; return null; }
            if (Path.IsPathRooted(target))
            {
                var root = Path.GetPathRoot(target)!;
                current = root;
                PushComponents(pending, target[root.Length..]);
            }
            else
            {
                PushComponents(pending, target);
            }
        }
        return current == Path.GetPathRoot(current) ? current : current.TrimEnd(Path.DirectorySeparatorChar);
    }

    /// <summary>
    /// Looks at one path component on disk: is it a link (and where to), or does it not exist. Nothing is remembered between calls: a link
    /// may be created or retargeted at any moment, so every resolution reads every component again.
    /// Returns false (with <paramref name="error"/>) when the component cannot be inspected.
    /// </summary>
    private static bool ProbeComponent(string path, out string? linkTarget, out bool missing, out string? error)
    {
        linkTarget = null;
        missing = false;
        error = null;
        var info = new FileInfo(path);

        if (!OperatingSystem.IsWindows())
        {
            // One lstat tells apart missing / link / anything else; only links need the second call for their target.
            // A component that cannot be inspected (no search permission on its parent) counts as missing, as it always has here.
            FileAttributes attributes;
            try { attributes = info.Attributes; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { attributes = (FileAttributes)(-1); }
            if ((int)attributes == -1) { missing = true; return true; }
            if (!attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        }

        try { linkTarget = info.LinkTarget; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; return false; }
        if (linkTarget is null && !Directory.Exists(path) && !File.Exists(path)) missing = true;
        return true;
    }

    private static void PushComponents(Stack<string> stack, string relative)
    {
        var parts = relative.Split(['/', Path.DirectorySeparatorChar]);
        for (var i = parts.Length - 1; i >= 0; i--) stack.Push(parts[i]);
    }
}
