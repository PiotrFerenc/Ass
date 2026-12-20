using System.ComponentModel;
using Ass.Application.Features.Code;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Repo-map group: repo_map, a compact structural overview of the C# solution for planning.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> RepoMapTools() =>
    [
        Fn(ToolNames.RepoMap, "Returns a compact map of the C# solution for planning: per project its path, target framework and project references, and per source file the public/internal top-level types with the signatures of their key members (no bodies). Files are ranked and limited to a character budget (max_chars, default 6000); the 'focus' keywords rank matching files/types first and 'path' restricts the map to a directory, file or project. Call once at the start of exploring an unfamiliar area, then use get_outline/read_file for details. Built from the Roslyn workspace and cached until files change. Read-only.", RepoMap),
    ];

    private async Task<string> RepoMap([Description("Optional workspace-relative directory, file or .csproj to restrict the map to.")] string? path = null,
        [Description("Optional keywords (space separated, e.g. 'order payment') ranking matching files, types and members first.")] string? focus = null,
        [Description("Maximum size of the map in characters (default 6000, 500..30000).")] int? max_chars = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetRepoMapQuery(Blank(path), Blank(focus), max_chars ?? RepoMapRenderer.DefaultMaxChars), ct), t => t);
}
