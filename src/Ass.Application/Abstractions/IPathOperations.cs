using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>Lists directories, and creates, copies, moves (renames) and deletes files and directories inside the workspace.</summary>
public interface IPathOperations
{
    /// <summary>Makes every check of <see cref="ApplyAsync"/> and reports what it would do, without changing anything.</summary>
    Task<Result<PathChange>> PreviewAsync(PathOperation operation, CancellationToken ct);
    Task<Result<PathChange>> ApplyAsync(PathOperation operation, CancellationToken ct);
    /// <summary>Makes every check of <see cref="ApplyBatchAsync"/> and reports what it would do, without changing anything.</summary>
    Task<Result<PathBatchChange>> PreviewBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct);
    /// <summary>
    /// Checks every operation first and changes nothing when one of them is refused. The operations must be independent of each other.
    /// When the file system fails half-way the batch stops there, and the error says how many operations were done.
    /// </summary>
    Task<Result<PathBatchChange>> ApplyBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct);
    /// <summary>Direct content of a directory (null = workspace root), including ignored and hidden entries.</summary>
    Task<Result<DirectoryListing>> ListAsync(string? path, CancellationToken ct);
}
