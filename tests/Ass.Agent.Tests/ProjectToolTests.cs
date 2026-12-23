using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class ProjectToolTests
{
    [Fact]
    public void Tools_are_registered_and_only_apply_needs_approval()
    {
        using var host = new ToolHost();
        foreach (var name in ToolNames.ProjectAll) Assert.Contains(name, ToolNames.All);
        Assert.Equal(["apply_project_edit"], ToolNames.ProjectApproval);
        Assert.Contains(ToolNames.ApplyProjectEdit, ToolNames.AlwaysApproval);
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == ToolNames.ApplyProjectEdit));
        foreach (var name in new[] { ToolNames.GetProjectInfo, ToolNames.GetDependencyGraph, ToolNames.PreviewEditProjectFiles })
            Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == name));
    }

    [Fact]
    public async Task Info_and_graph_render_plain_text()
    {
        using var host = new ToolHost();
        var info = await host.Call("get_project_info");
        Assert.Contains("A (src/A/A.csproj)", info);
        Assert.Contains("net10.0", info);
        Assert.Contains("X 1.0", info);
        var graph = await host.Call("get_dependency_graph", ("layers", "Domain,App"));
        Assert.Contains("A -> B", graph);
        Assert.Contains("Cycles: none", graph);
    }

    [Fact]
    public async Task Preview_stores_diff_for_approval_and_apply_returns_changed_files()
    {
        using var host = new ToolHost();
        var args = System.Text.Json.JsonDocument.Parse("""[{"paths":["a.csproj"],"operations":[{"op":"set_property","name":"Nullable","value":"enable"}]}]""").RootElement;
        var text = await host.Call("preview_edit_project_files", ("edits", args));
        Assert.Contains("Preview id: pe-1", text);
        Assert.Contains("apply_project_edit", text);
        var cache = (PreviewCache)host.Services.GetService(typeof(PreviewCache))!;
        Assert.Contains("PROJECT-DIFF", cache.Get("pe-1"));
        Assert.Contains("a.csproj", await host.Call("apply_project_edit", ("preview_id", "pe-1")));
    }
}
