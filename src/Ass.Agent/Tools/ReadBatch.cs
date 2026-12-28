using System.Text.Json.Serialization;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>One entry of read_files; the names are those of the read_file parameters.</summary>
internal sealed record ReadItem(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("offset_line")] int? OffsetLine = null,
    [property: JsonPropertyName("max_lines")] int? MaxLines = null);

/// <summary>Turns the arguments of read_files into ranges, for the tool and for the history pruner, so they agree on what a call read.</summary>
internal static class ReadBatch
{
    public static IReadOnlyList<FileRange?> Ranges(ReadItem?[]? items) =>
        (items ?? []).Select(i => i is null ? null : new FileRange(i.Path, i.OffsetLine, i.MaxLines)).ToList();

    /// <summary>The files a call names; empty when the list is missing or malformed.</summary>
    public static IReadOnlyList<string> Paths(FunctionCallContent call) =>
        (ToolArgs.List<ReadItem?>(call.Arguments?.ToDictionary(), "files") ?? []).Select(i => i?.Path).OfType<string>().ToList();
}
