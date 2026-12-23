using System.ComponentModel;
using Ass.Application.Features.Files;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Whole files and directories: copy_path, move_path (also renames), delete_path, create_directory, list_directory.</summary>
internal sealed partial class ToolCatalog
{
    private const string DestinationPath = "Complete new path (not the target directory), workspace-relative.";
    private const string OverwriteFile = "Replace an existing file (never a directory).";

    private IEnumerable<AIFunction> PathTools() =>
    [
        Fn(ToolNames.CopyPath, "Copies a file or a whole directory inside the workspace, binary files included. Requires user approval.", CopyPath),
        Fn(ToolNames.MovePath, "Moves or renames a file or a whole directory inside the workspace. Contents are not changed: for a C# file whose namespace should follow use preview_move_file. Requires user approval.", MovePath),
        Fn(ToolNames.DeletePath, "Deletes a file or directory inside the workspace. Requires user approval; a directory that is not empty needs recursive=true.", DeletePath),
        Fn(ToolNames.CreateDirectory, "Creates an empty directory (rarely needed: writing, copying and moving create missing parents). Requires user approval.", CreateDirectory),
        Fn(ToolNames.ListDirectory, "Lists the direct content of a directory with file sizes, including hidden, git-ignored and empty entries that glob leaves out.", ListDirectory),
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

    private async Task<string> ListDirectory([Description("Workspace-relative path (default: the root).")] string? path = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ListDirectoryQuery(path), ct).ConfigureAwait(false), ToolOutput.Directory);

    private async Task<string> ChangePath(PathOperation operation, CancellationToken ct) =>
        Render(await mediator.Send(new ApplyPathOperationCommand(operation), ct).ConfigureAwait(false), ToolOutput.PathChanged);
}
