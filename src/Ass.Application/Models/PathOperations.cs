namespace Ass.Application.Models;

public enum PathOperationKind { Copy, Move, Delete, CreateDirectory }

/// <summary>
/// One change of a whole file or directory. <paramref name="Destination"/> is the complete new path (never "the directory to put it in")
/// and is null for a deletion and for a new directory. <paramref name="Overwrite"/> only ever replaces a file by a file; <paramref name="Recursive"/> is needed
/// to delete a directory that is not empty.
/// </summary>
public sealed record PathOperation(PathOperationKind Kind, string Source, string? Destination = null, bool Overwrite = false, bool Recursive = false);

/// <summary>What a <see cref="PathOperation"/> does (preview) or did (result). Paths are workspace-relative.</summary>
/// <param name="Files">Number of files involved (1 for a file or a symbolic link).</param>
/// <param name="NotInCheckpoint">Files that would be lost or moved but are git-ignored, so /undo cannot bring them back.</param>
/// <param name="Sample">The first files of a directory; empty for a single file.</param>
public sealed record PathChange(PathOperationKind Kind, string Source, string? Destination, bool IsDirectory, int Files, long Bytes,
    bool Overwrites, int NotInCheckpoint, IReadOnlyList<string> Sample);

/// <summary>What a batch of <see cref="PathOperation"/>s does (preview) or did (result), in the order of the request.</summary>
/// <param name="NotInCheckpoint">The same as <see cref="PathChange.NotInCheckpoint"/> for the whole batch; the single changes leave it 0.</param>
public sealed record PathBatchChange(IReadOnlyList<PathChange> Changes, int NotInCheckpoint);

/// <summary>One entry of a directory. <paramref name="Size"/> is null for directories, <paramref name="LinkTarget"/> is set for symbolic links.</summary>
public sealed record DirectoryEntry(string Name, bool IsDirectory, long? Size, bool IsEmptyDirectory, bool Ignored, string? LinkTarget);

/// <summary>Direct content of a directory, directories first; <paramref name="Total"/> counts the entries that were cut off as well.</summary>
public sealed record DirectoryListing(string Path, IReadOnlyList<DirectoryEntry> Entries, int Total);
