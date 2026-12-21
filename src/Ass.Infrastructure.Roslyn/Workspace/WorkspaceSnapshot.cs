using System.Security.Cryptography;

namespace Ass.Infrastructure.Roslyn.Workspace;

/// <summary>
/// Identity of a file on disk at one moment: last write time and length, plus a content hash when the write time was
/// too close to the moment of capture for the timestamp alone to be trusted (the same rule git uses for "racy" index
/// entries: a second write within the timestamp granularity that keeps the length would otherwise go unnoticed).
/// </summary>
internal readonly record struct FileStamp(long Ticks, long Length, string? Hash)
{
    /// <summary>A file written less than this long before the capture gets a content hash.</summary>
    internal static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    /// <summary>A stamp that never compares as unchanged: forces the file to be read again.</summary>
    public static FileStamp Unknown { get; } = new(-1, -1, "?");

    public static FileStamp? Read(string path, DateTime capturedUtc)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? Of(info, capturedUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static FileStamp Of(FileInfo info, DateTime capturedUtc)
    {
        var ticks = info.LastWriteTimeUtc.Ticks;
        var racy = ticks >= (capturedUtc - RacyWindow).Ticks;
        return new FileStamp(ticks, info.Length, racy ? HashOf(info.FullName) : null);
    }

    /// <summary>True when <paramref name="now"/> (the same path, captured later) describes the same content as this stamp.</summary>
    public bool Unchanged(FileStamp now, string path) =>
        Ticks == now.Ticks && Length == now.Length && (Hash is null || Hash == (now.Hash ?? HashOf(path)));

    private static string HashOf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "?" + Guid.NewGuid().ToString("N"); // unreadable: never equal to anything, so the file counts as changed
        }
    }
}

/// <summary>
/// What the workspace looked like on disk when it was loaded or last checked: every <c>.cs</c> file under the root
/// (the stamps say which documents to re-read; files that appeared or disappeared are added or removed by the
/// workspace service where that is safe) and every build input (project and solution files, Directory.Build.*,
/// Directory.Packages.props, restore output and similar), where any difference means reload.
/// </summary>
internal sealed class WorkspaceSnapshot
{
    internal const string AssetsFileName = "project.assets.json";
    private static readonly string[] InheritedInputNames = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules" };

    public DateTime CapturedUtc { get; private init; }
    public Dictionary<string, FileStamp> Sources { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, FileStamp> Inputs { get; } = new(StringComparer.Ordinal);

    /// <summary>Walks the tree; a cancelled walk throws and leaves nothing behind.</summary>
    public static WorkspaceSnapshot Capture(string rootPath, CancellationToken ct = default)
    {
        var snapshot = new WorkspaceSnapshot { CapturedUtc = DateTime.UtcNow };
        var root = Path.GetFullPath(rootPath);
        snapshot.Walk(new DirectoryInfo(root), ct);
        // MSBuild also imports these from the directories above the root.
        for (var dir = Path.GetDirectoryName(root); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            foreach (var name in InheritedInputNames)
            {
                var path = Path.Combine(dir, name);
                if (FileStamp.Read(path, snapshot.CapturedUtc) is { } stamp) { snapshot.Inputs[path] = stamp; }
            }
        }
        return snapshot;
    }

    /// <summary>
    /// Null when no build input differs; otherwise a short reason for the log. Source files are not compared here:
    /// the workspace service decides per file whether it can follow the change without a reload.
    /// </summary>
    public string? InputChange(WorkspaceSnapshot now)
    {
        foreach (var (path, stamp) in Inputs)
        {
            if (!now.Inputs.TryGetValue(path, out var cur)) { return $"build input removed: {path}"; }
            if (!stamp.Unchanged(cur, path)) { return $"build input changed: {path}"; }
        }
        if (now.Inputs.Count != Inputs.Count)
        {
            return $"build input added: {now.Inputs.Keys.First(p => !Inputs.ContainsKey(p))}";
        }
        return null;
    }

    private void Walk(DirectoryInfo dir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IEnumerable<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        try
        {
            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo sub)
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) { continue; }
                    if (sub.Name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                    {
                        // restore output: present or absent, it decides how references resolve
                        var assets = Path.Combine(sub.FullName, AssetsFileName);
                        if (FileStamp.Read(assets, CapturedUtc) is { } stamp) { Inputs[assets] = stamp; }
                    }
                    // dot-directories are excluded by the SDK's default globs (and hold .git, .vs, nested worktrees...)
                    if (SkippedDirectories.Contains(sub.Name) || sub.Name.StartsWith('.')) { continue; }
                    Walk(sub, ct);
                }
                else if (entry is FileInfo file)
                {
                    // Checked per file as well: a recently written file is hashed, and a directory can hold thousands.
                    ct.ThrowIfCancellationRequested();
                    if (file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)) { Sources[file.FullName] = FileStamp.Of(file, CapturedUtc); }
                    else if (RoslynWorkspaceService.IsBuildInput(file.Name)) { Inputs[file.FullName] = FileStamp.Of(file, CapturedUtc); }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // directory vanished or became unreadable mid-walk: whatever is missing shows up as a difference
        }
    }
}
