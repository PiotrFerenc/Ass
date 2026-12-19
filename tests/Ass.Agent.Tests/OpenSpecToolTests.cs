using Ass.Agent.Tools;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class OpenSpecToolTests
{
    [Fact]
    public void Only_archive_requires_approval()
    {
        using var host = new ToolHost();
        Assert.Equal(["openspec_list", "openspec_validate", "openspec_archive"], ToolNames.OpenSpecAll);
        foreach (var name in ToolNames.OpenSpecAll) Assert.Contains(name, ToolNames.All);
        Assert.Equal(["openspec_archive"], ToolNames.OpenSpecAll.Where(ToolNames.AlwaysApproval.Contains));
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "openspec_archive"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "openspec_list"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "openspec_validate"));
    }

    [Fact]
    public async Task List_renders_specs_and_changes()
    {
        using var host = new ToolHost();
        host.OpenSpec.Overview = new([new("auth", 3)], [new("add-2fa", true, 1, 4, ["auth"]), new("wip", false, 0, 0, [])]);
        var text = await host.Call("openspec_list");
        Assert.Contains("auth: 3 requirement(s)", text);
        Assert.Contains("add-2fa: tasks 1/4, specs: auth", text);
        Assert.Contains("wip: tasks 0/0, NO proposal.md, specs: (no deltas)", text);
    }

    [Fact]
    public async Task Validate_lists_issues_and_valid_changes()
    {
        using var host = new ToolHost();
        host.OpenSpec.Validations.Add(new("good", []));
        host.OpenSpec.Validations.Add(new("bad", [new("openspec/changes/bad/proposal.md", "Missing proposal.md")]));
        var text = await host.Call("openspec_validate");
        Assert.Contains("good: valid", text);
        Assert.Contains("bad: 1 issue(s)\n  openspec/changes/bad/proposal.md: Missing proposal.md", text.Replace("\r\n", "\n"));
        Assert.Equal("There are no active changes.", await host.Call("openspec_validate", ("change_id", "nothing")));
    }

    [Fact]
    public async Task Archive_passes_arguments_and_reports_the_result()
    {
        using var host = new ToolHost();
        var text = await host.Call("openspec_archive", ("change_id", "add-2fa"), ("allow_open_tasks", true));
        Assert.Equal("add-2fa|True", host.OpenSpec.Archived.Single());
        Assert.Contains("Archived to openspec/changes/archive/2026-12-19-add-2fa. Requirements: 1 added, 2 modified, 0 removed, 0 renamed.", text);
        Assert.StartsWith("ERROR", await host.Call("openspec_archive", ("change_id", " ")));
    }
}
