using Ass.Application.Models;

namespace Ass.Agent.Tools;

/// <summary>One entry of copy_paths and move_paths.</summary>
internal sealed record PathPair(string Source, string Destination);

/// <summary>
/// Turns the arguments of copy_paths, move_paths and delete_paths into operations. The tool, the approval prompt and the history pruner
/// all go through here, so the user approves exactly what the call does.
/// </summary>
internal static class PathBatch
{
    public static IReadOnlyList<PathOperation> Pairs(PathOperationKind kind, PathPair?[]? items, bool overwrite) =>
        (items ?? []).Select(i => new PathOperation(kind, i?.Source!, i?.Destination, Overwrite: overwrite)).ToList();

    public static IReadOnlyList<PathOperation> Deletions(string[]? paths, bool recursive) =>
        (paths ?? []).Select(p => new PathOperation(PathOperationKind.Delete, p, Recursive: recursive)).ToList();

    /// <summary>The operations of a call as the model sent it; null for another tool, or when the list is missing or malformed.</summary>
    public static IReadOnlyList<PathOperation>? FromArguments(string toolName, IReadOnlyDictionary<string, object?>? arguments) => toolName switch
    {
        ToolNames.CopyPaths => ToolArgs.List<PathPair?>(arguments, "items") is { } items ? Pairs(PathOperationKind.Copy, items, ToolArgs.Bool(arguments, "overwrite")) : null,
        ToolNames.MovePaths => ToolArgs.List<PathPair?>(arguments, "items") is { } items ? Pairs(PathOperationKind.Move, items, ToolArgs.Bool(arguments, "overwrite")) : null,
        ToolNames.DeletePaths => ToolArgs.List<string>(arguments, "paths") is { } paths ? Deletions(paths, ToolArgs.Bool(arguments, "recursive")) : null,
        _ => null,
    };
}
