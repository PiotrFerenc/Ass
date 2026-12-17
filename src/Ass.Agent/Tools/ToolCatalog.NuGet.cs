using System.ComponentModel;
using Ass.Application.Features.NuGet;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> NuGetTools() =>
    [
        Fn(ToolNames.NuGetSearch, "Searches NuGet packages (read-only, no approval) via 'dotnet package search'. Only the query text is sent to the configured NuGet sources. Returns id, latest version, downloads and a truncated description.", NuGetSearch),
        Fn(ToolNames.NuGetListOutdated, "Lists outdated NuGet packages (read-only, no approval) of the whole solution or one project via 'dotnet list package --outdated', and by default also known vulnerable packages ('--vulnerable'). The project must be restored. Output is capped.", NuGetListOutdated),
        Fn(ToolNames.NuGetAdd, "Adds or updates a NuGet package in one project via 'dotnet add <project> package'. Requires user approval. Returns the exact command and the diff of the changed project/props files. The project must be inside the workspace.", NuGetAdd),
    ];

    private async Task<string> NuGetSearch([Description("Search text, e.g. 'json serializer' or a package id.")] string query,
        [Description("Maximum number of results (1-100, default 20).")] int? take = null,
        [Description("Include prerelease versions.")] bool prerelease = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new NuGetSearchQuery(query, take, prerelease), ct), NuGetToolOutput.Search);

    private async Task<string> NuGetListOutdated([Description("Optional project/solution path relative to the workspace root (default: the workspace).")] string? project = null,
        [Description("Consider prerelease versions as updates.")] bool include_prerelease = false,
        [Description("Also list packages with known vulnerabilities (default true).")] bool include_vulnerable = true,
        [Description("Include transitive packages in the vulnerability check.")] bool include_transitive = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new NuGetListOutdatedQuery(Blank(project), include_prerelease, include_vulnerable, include_transitive), ct), NuGetToolOutput.Outdated);

    private async Task<string> NuGetAdd([Description("Project file (.csproj/.fsproj/.vbproj) relative to the workspace root.")] string project,
        [Description("NuGet package id, e.g. 'Newtonsoft.Json'.")] string package_id,
        [Description("Exact version (default: latest stable). Not together with prerelease.")] string? version = null,
        [Description("Use the latest prerelease version.")] bool prerelease = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new NuGetAddCommand(project, package_id, Blank(version), prerelease), ct), NuGetToolOutput.Add);
}
