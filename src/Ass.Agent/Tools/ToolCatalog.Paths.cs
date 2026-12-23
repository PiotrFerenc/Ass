using System.ComponentModel;
using Ass.Application.Features.Files;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Whole files and directories: copy_path, move_path (also renames), delete_path, create_directory, list_directory;
/// copy_paths, move_paths and delete_paths do the same for a list, under one approval.</summary>
internal sealed partial class ToolCatalog
{
    private const string DestinationPath = "Complete new path (not the target directory), workspace-relative.";
    private const string BatchItems = "At most 100 entries; destination is the complete new path.";
    private const string OverwriteFile = "Replace an existing file (never a directory).";

    private IEnumerable<AIFunction> PathTools() =>
    [
        Fn(ToolNames.CopyPath, "Copies a file or a whole directory inside the workspace, binary files included. Requires user approval.", CopyPath),
        Fn(ToolNames.MovePath, "Moves or renames a file or a whole directory inside the workspace. Contents are not changed: for a C# file whose namespace should follow use preview_move_files. Requires user approval.", MovePath),
        Fn(ToolNames.DeletePath, "Deletes a file or directory inside the workspace. Requires user approval; a directory that is not empty needs recursive=true.", DeletePath),
        Fn(ToolNames.CreateDirectory, "Creates an empty directory (rarely needed: writing, copying and moving create missing parents). Requires user approval.", CreateDirectory),
        Fn(ToolNames.ListDirectory, "Lists the direct content of a directory with file sizes, including hidden, git-ignored and empty entries that glob leaves out.", ListDirectory),
        Fn(ToolNames.CopyPaths, "copy_path for several entries with one approval. All are checked first; if one is refused nothing is copied.", CopyPaths),
        Fn(ToolNames.MovePaths, "move_path for several entries with one approval. All are checked first; if one is refused nothing is moved.", MovePaths),
        Fn(ToolNames.DeletePaths, "delete_path for several files or directories with one approval. All are checked first; if one is refused nothing is deleted.", DeletePaths),
    ];

    private Task<string> CopyPath([Description(WsPath)] string source, [Description(DestinationPath)] string destination,
        [Description(OverwriteFile)] bool overwrite = false, CancellationToken ct = default) =>
        ChangePath(new PathOperation(PathOperationKind.Copy, source, destination, Overwrite: overwrite), ct);

    private Task<string> MovePath([Description(WsPath)] string source, [Description(DestinationPath)] string destination,
        [Description(OverwriteFile)] bool overwrite = false, CancellationToken ct = default) =>
        ChangePath(new PathOperation(PathOperationKind.Move, source, destination, Overwrite: overwrite), ct);

    private Task<string> DeletePath([Description(WsPath)] string path,
        [Description("Delete a directory together with everything in it.")] bool recursive = false, CancellationToken ct = default) =>
        ChangePath(new PathOperation(PathOperationKind.Delete, path, Recursive: recursive), ct);

    private Task<string> CreateDirectory([Description(WsPath)] string path, CancellationToken ct = default) =>
        ChangePath(new PathOperation(PathOperationKind.CreateDirectory, path), ct);

    private Task<string> CopyPaths([Description(BatchItems)] PathPair[] items,
        [Description("Replace existing files.")] bool overwrite = false, CancellationToken ct = default) =>
        ChangePaths(PathBatch.Pairs(PathOperationKind.Copy, items, overwrite), ct);

    private Task<string> MovePaths([Description(BatchItems)] PathPair[] items,
        [Description("Replace existing files.")] bool overwrite = false, CancellationToken ct = default) =>
        ChangePaths(PathBatch.Pairs(PathOperationKind.Move, items, overwrite), ct);

    private Task<string> DeletePaths([Description("Workspace-relative paths, at most 100.")] string[] paths,
        [Description("Delete directories together with everything in them.")] bool recursive = false, CancellationToken ct = default) =>
        ChangePaths(PathBatch.Deletions(paths, recursive), ct);

    private async Task<string> ListDirectory([Description("Workspace-relative path (default: the root).")] string? path = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ListDirectoryQuery(path), ct).ConfigureAwait(false), ToolOutput.Directory);

    private async Task<string> ChangePath(PathOperation operation, CancellationToken ct) =>
        Render(await mediator.Send(new ApplyPathOperationCommand(operation), ct).ConfigureAwait(false), ToolOutput.PathChanged);

    private async Task<string> ChangePaths(IReadOnlyList<PathOperation> operations, CancellationToken ct) =>
        Render(await mediator.Send(new ApplyPathBatchCommand(operations), ct).ConfigureAwait(false), ToolOutput.PathsChanged);
}
