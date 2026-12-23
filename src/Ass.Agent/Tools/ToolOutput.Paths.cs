using System.Globalization;
using System.Text;
using Ass.Application.Models;

namespace Ass.Agent.Tools;

internal static partial class ToolOutput
{
    /// <summary>
    /// Result of copy_path, move_path and delete_path. <see cref="Runtime.HistoryPruner"/> recognises a successful call by the first word.
    /// </summary>
    public static string PathChanged(PathChange c) => c.Kind switch
    {
        PathOperationKind.Copy => $"Copied {Subject(c)} to {c.Destination}{Replaced(c)}.",
        PathOperationKind.Move => $"Moved {Subject(c)} to {c.Destination}{Replaced(c)}.",
        PathOperationKind.CreateDirectory => $"Created directory {c.Source}.",
        _ => $"Deleted {Subject(c)}.",
    };

    /// <summary>What the approval prompt shows: the operation, the first files of a directory, and what /undo cannot bring back.</summary>
    public static string PathPreview(PathChange c)
    {
        if (c.Kind == PathOperationKind.CreateDirectory) return $"Create directory {c.Source}";
        var sb = new StringBuilder();
        sb.Append(c.Kind switch { PathOperationKind.Copy => "Copy ", PathOperationKind.Move => "Move ", _ => "Delete " }).Append(Subject(c));
        if (c.Destination is not null) sb.Append("\n  to ").Append(c.Destination);
        if (c.Overwrites) sb.Append("\nThe existing destination file is REPLACED.");
        if (c.NotInCheckpoint > 0)
            sb.Append(CultureInfo.InvariantCulture, $"\nWARNING: {c.NotInCheckpoint} of the affected files are ignored by git; /undo cannot restore them.");
        foreach (var file in c.Sample) sb.Append("\n  ").Append(file);
        if (c.IsDirectory && c.Files > c.Sample.Count) sb.Append(CultureInfo.InvariantCulture, $"\n  ... and {c.Files - c.Sample.Count} more files");
        return Bound(sb.ToString());
    }

    /// <summary>Result of copy_paths, move_paths and delete_paths: totals only, the call already lists the paths. Starts like <see cref="PathChanged"/>.</summary>
    public static string PathsChanged(PathBatchChange b)
    {
        var replaced = b.Changes.Count(c => c.Overwrites);
        return $"{Verb(b, "Copied", "Moved", "Deleted")} {Totals(b)}{(replaced > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {replaced} existing files were replaced") : "")}.";
    }

    /// <summary>The approval prompt of a batch. Every entry is listed: nothing may be approved unseen, so the usual output limit does not apply.</summary>
    public static string PathsPreview(PathBatchChange b)
    {
        var sb = new StringBuilder($"{Verb(b, "Copy", "Move", "Delete")} {Totals(b)}");
        if (b.NotInCheckpoint > 0)
            sb.Append(CultureInfo.InvariantCulture, $"\nWARNING: {b.NotInCheckpoint} of the affected files are ignored by git; /undo cannot restore them.");
        foreach (var c in b.Changes)
        {
            sb.Append("\n  ").Append(Subject(c));
            if (c.Destination is not null) sb.Append(" to ").Append(c.Destination);
            if (c.Overwrites) sb.Append("  (existing file is REPLACED)");
        }
        return sb.ToString();
    }

    private static string Verb(PathBatchChange b, string copy, string move, string delete) =>
        b.Changes[0].Kind switch { PathOperationKind.Copy => copy, PathOperationKind.Move => move, _ => delete };

    private static string Totals(PathBatchChange b)
    {
        var files = b.Changes.Sum(c => c.Files);
        return string.Create(CultureInfo.InvariantCulture, $"{b.Changes.Count} {(b.Changes.Count == 1 ? "entry" : "entries")} ({files} {(files == 1 ? "file" : "files")}, {Size(b.Changes.Sum(c => c.Bytes))})");
    }

    /// <summary>One line per entry: "name/" for directories, "name  size" for files, "name -> target" for links.</summary>
    public static string Directory(DirectoryListing d) => $"{d.Path} ({d.Total} {(d.Total == 1 ? "entry" : "entries")})\n" + Lines(d.Entries.Select(e =>
            e.Name + (e.LinkTarget is not null ? $" -> {e.LinkTarget}" : e.IsDirectory ? "/" : e.Size is { } size ? "  " + Size(size) : "")
            + (e.IsEmptyDirectory ? "  (empty)" : "") + (e.Ignored ? "  (ignored)" : ""))
        .Concat(d.Total > d.Entries.Count ? [$"[{d.Total - d.Entries.Count} more entries not shown]"] : []), "Empty directory.");

    private static string Subject(PathChange c) => c.IsDirectory
        ? string.Create(CultureInfo.InvariantCulture, $"directory {c.Source} ({c.Files} {(c.Files == 1 ? "file" : "files")}, {Size(c.Bytes)})")
        : $"file {c.Source}";

    private static string Replaced(PathChange c) => c.Overwrites ? " (replaced the existing file)" : "";

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:0.#} MB"),
    };
}
