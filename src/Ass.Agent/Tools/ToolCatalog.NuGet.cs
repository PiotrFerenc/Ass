using System.ComponentModel;
using System.Text.Json.Serialization;
using Ass.Application.Features.NuGet;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> NuGetTools() =>
    [
        Fn(ToolNames.NuGetSearch, "Searches NuGet packages (read-only, no approval) via 'dotnet package search'. Only the query text is sent to the configured NuGet sources. Returns id, latest version, downloads and a truncated description.", NuGetSearch),
        Fn(ToolNames.NuGetListOutdated, "Lists outdated NuGet packages (read-only, no approval) of the whole solution or one project via 'dotnet list package --outdated', and by default also known vulnerable packages ('--vulnerable'). The project must be restored.", NuGetListOutdated),
        Fn(ToolNames.NuGetAdd, "Adds or updates NuGet packages in one or more projects via 'dotnet add <project> package', with one approval. Entries run in order and the first failure stops the call. Returns the commands and the diff of the changed project/props files.", NuGetAdd),
    ];

    private async Task<string> NuGetSearch([Description("Search text, e.g. 'json serializer' or a package id.")] string query,
        [Description("Maximum number of results (1-100, default 20).")] int? take = null,
        [Description("Include prerelease versions.")] bool prerelease = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new NuGetSearchQuery(query, take, prerelease), ct), NuGetToolOutput.Search);

    private async Task<string> NuGetListOutdated([Description(ProjOrSln)] string? project = null,
        [Description("Consider prerelease versions as updates.")] bool include_prerelease = false,
        [Description("Also list packages with known vulnerabilities (default true).")] bool include_vulnerable = true,
        [Description("Include transitive packages in the vulnerability check.")] bool include_transitive = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new NuGetListOutdatedQuery(Blank(project), include_prerelease, include_vulnerable, include_transitive), ct), NuGetToolOutput.Outdated);

    private async Task<string> NuGetAdd([Description("At most 50. project: .csproj/.fsproj/.vbproj; version: exact, default latest stable; prerelease: latest prerelease instead of a version.")] PackageItem[] packages, CancellationToken ct = default) =>
        Render(await mediator.Send(new NuGetAddCommand(PackageItem.ToAdd(packages)), ct), NuGetToolOutput.Add);
}

/// <summary>One entry of nuget_add.</summary>
internal sealed record PackageItem(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("package_id")] string PackageId,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("prerelease")] bool Prerelease = false)
{
    /// <summary>Used by the tool and the approval prompt, so the user approves exactly the commands that run.</summary>
    public static IReadOnlyList<PackageToAdd> ToAdd(PackageItem?[]? items) =>
        (items ?? []).Select(i => i is null ? null! : new PackageToAdd(i.Project, i.PackageId, i.Version, i.Prerelease)).ToList();
}
