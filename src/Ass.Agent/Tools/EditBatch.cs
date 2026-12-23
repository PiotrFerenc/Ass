using System.Text.Json;
using System.Text.Json.Serialization;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>One entry of edit_files; the names are those of the edit_file parameters.</summary>
internal sealed record EditItem(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("old_text")] string OldText,
    [property: JsonPropertyName("new_text")] string NewText,
    [property: JsonPropertyName("replace_all")] bool ReplaceAll = false);

/// <summary>
/// Turns the arguments of edit_files into edits. The tool, the approval prompt, the plan mode guard, the history pruner and the workspace
/// refresh all go through here, so they agree on what a call touches.
/// </summary>
public static class EditBatch
{
    internal static IReadOnlyList<FileEdit> Edits(EditItem?[]? items) =>
        (items ?? []).Select(i => i is null ? null! : new FileEdit(i.Path, i.OldText, i.NewText, i.ReplaceAll)).ToList();

    /// <summary>The edits of a call as the model sent it; null when the list is missing or malformed.</summary>
    internal static IReadOnlyList<FileEdit>? FromArguments(IReadOnlyDictionary<string, object?>? arguments) =>
        ToolArgs.List<EditItem?>(arguments, "edits") is { } items ? Edits(items) : null;

    /// <summary>The files an edit_files call names, each spelling once; empty when the list is missing or malformed.</summary>
    public static IReadOnlyList<string> Paths(IReadOnlyDictionary<string, object?>? arguments) =>
        (FromArguments(arguments) ?? []).Select(e => e?.Path).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
}
