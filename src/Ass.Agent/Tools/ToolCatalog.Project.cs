using System.ComponentModel;
using Ass.Application.Abstractions;
using Ass.Application.Features.Project;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> ProjectTools() =>
    [
        Fn(ToolNames.GetProjectInfo, "Read-only: lists the projects of the workspace (or of one .sln/.slnx/.csproj/directory) with target framework(s), output type, LangVersion, Nullable, ImplicitUsings, test-project flag, project references and package references (id + version; versions from Directory.Packages.props are resolved). Properties from Directory.Build.props are merged; conditional groups are ignored.", GetProjectInfo),
        Fn(ToolNames.GetDependencyGraph, "Read-only: project-to-project reference graph as an adjacency list with cycles flagged. With layers (comma-separated, innermost first, e.g. 'Domain,Application,Infrastructure,Cli'; a project belongs to the layer whose name is one of its dot-separated name segments) it also reports references pointing outward and references that skip layers. With include_namespaces it lists cross-project namespace uses found in using directives (capped).", GetDependencyGraph),
        Fn(ToolNames.PreviewEditProjectFile, "Previews structured edits of a .csproj, Directory.Build.props, Directory.Packages.props or .targets file inside the workspace, preserving formatting. Each operation has op (set_property | add_package_reference | remove_package_reference | add_project_reference | remove_project_reference | add_item | remove_item), name and value: set_property name=property value=new value; *_package_reference name=package id value=version (in Directory.Packages.props this edits PackageVersion); *_project_reference name=any label, value=relative path of the referenced .csproj; add_item/remove_item name=item type (e.g. Compile, None, InternalsVisibleTo) value=Include. Read-only; returns a diff and a preview_id for apply_project_edit.", PreviewEditProjectFile),
        Fn(ToolNames.ApplyProjectEdit, "Applies a project file edit previewed by preview_edit_project_file, by preview_id. Requires user approval; fails with project.stale if the file changed since the preview.", ApplyProjectEdit),
    ];

    private async Task<string> GetProjectInfo([Description("Optional .sln/.slnx/.csproj file or directory relative to the workspace root (default: every project in the workspace).")] string? path = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetProjectInfoQuery(Blank(path)), ct), ProjectToolOutput.Info);

    private async Task<string> GetDependencyGraph([Description("Optional .sln/.slnx/.csproj file or directory relative to the workspace root (default: every project).")] string? path = null,
        [Description("Optional layer order, innermost first, comma-separated, e.g. 'Domain,Application,Infrastructure,Cli'.")] string? layers = null,
        [Description("Also list namespace-level uses between projects.")] bool include_namespaces = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetDependencyGraphQuery(Blank(path), Blank(layers), include_namespaces), ct), ProjectToolOutput.Graph);

    private async Task<string> PreviewEditProjectFile([Description("Path of the project/props/targets file, relative to the workspace root.")] string path,
        [Description("Operations applied in order: [{\"op\":\"add_package_reference\",\"name\":\"Newtonsoft.Json\",\"value\":\"13.0.3\"}].")] ProjectEditOperation[] operations, CancellationToken ct = default)
    {
        var r = await mediator.Send(new PreviewEditProjectFileQuery(path, operations ?? []), ct).ConfigureAwait(false);
        if (r.IsSuccess) previews.Store(r.Value.PreviewId, ToolOutput.PreviewDiffText(r.Value));
        return Render(r, p => ToolOutput.Preview(p).Replace("call apply_refactoring (or apply_syntax_edit for member edits)", "call apply_project_edit"));
    }

    private async Task<string> ApplyProjectEdit([Description("Id returned by preview_edit_project_file.")] string preview_id, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplyProjectEditCommand(preview_id), ct), a => $"Applied. Changed files: {string.Join(", ", a.ChangedFiles)}");
}
