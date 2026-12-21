using System.ComponentModel;
using Ass.Application.Abstractions;
using Ass.Application.Features.Project;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> ProjectTools() =>
    [
        Fn(ToolNames.GetProjectInfo, "Read-only: lists the projects of the workspace (or of one solution/project/directory) with target frameworks, output type, LangVersion, Nullable, ImplicitUsings, test-project flag, project and package references (central package versions resolved; Directory.Build.props merged; conditional groups ignored).", GetProjectInfo),
        Fn(ToolNames.GetDependencyGraph, "Read-only: project-to-project reference graph as an adjacency list with cycles flagged. With 'layers' it also reports references pointing outward or skipping layers (a project belongs to the layer named by one of its dot-separated name segments). include_namespaces lists cross-project namespace uses (capped).", GetDependencyGraph),
        Fn(ToolNames.PreviewEditProjectFile, "Previews structured, formatting-preserving edits of a .csproj, .props or .targets file. Each operation has op, name and value: set_property (name=property, value=new value); add_package_reference/remove_package_reference (name=package id, value=version; in Directory.Packages.props this edits PackageVersion); add_project_reference/remove_project_reference (name=any label, value=relative path of the referenced .csproj); add_item/remove_item (name=item type, e.g. Compile, InternalsVisibleTo; value=Include). Read-only; apply with apply_project_edit.", PreviewEditProjectFile),
        Fn(ToolNames.ApplyProjectEdit, "Applies a project file edit previewed by preview_edit_project_file, by preview_id. Requires user approval; fails with project.stale if the file changed since the preview.", ApplyProjectEdit),
    ];

    private async Task<string> GetProjectInfo([Description(ScopePath)] string? path = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetProjectInfoQuery(Blank(path)), ct), ProjectToolOutput.Info);

    private async Task<string> GetDependencyGraph([Description(ScopePath)] string? path = null,
        [Description("Layer order, innermost first, comma-separated, e.g. 'Domain,Application,Infrastructure,Cli'.")] string? layers = null,
        [Description("Also list namespace-level uses between projects.")] bool include_namespaces = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetDependencyGraphQuery(Blank(path), Blank(layers), include_namespaces), ct), ProjectToolOutput.Graph);

    private async Task<string> PreviewEditProjectFile([Description("Project/props/targets file, workspace-relative.")] string path,
        [Description("Operations applied in order: [{\"op\":\"add_package_reference\",\"name\":\"Newtonsoft.Json\",\"value\":\"13.0.3\"}].")] ProjectEditOperation[] operations, CancellationToken ct = default)
    {
        var r = await mediator.Send(new PreviewEditProjectFileQuery(path, operations ?? []), ct).ConfigureAwait(false);
        if (r.IsSuccess) previews.Store(r.Value.PreviewId, ToolOutput.PreviewDiffText(r.Value));
        return Render(r, p => ToolOutput.Preview(p).Replace("call apply_refactoring (or apply_syntax_edit for member edits)", "call apply_project_edit"));
    }

    private async Task<string> ApplyProjectEdit([Description("Id returned by preview_edit_project_file.")] string preview_id, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplyProjectEditCommand(preview_id), ct), ToolOutput.Applied);
}
