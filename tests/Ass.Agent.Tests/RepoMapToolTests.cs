using Ass.Agent.Tools;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class RepoMapToolTests
{
    private static RepoMap Map() => new([new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [],
        [new RepoMapFile("src/Core/Orders.cs", [new RepoMapType("OrderService", "public class OrderService", ["void Place(Order o)"])])])]);

    [Fact]
    public void Tool_is_registered_read_only_without_approval()
    {
        using var host = new ToolHost();
        Assert.Contains(ToolNames.RepoMap, ToolNames.All);
        Assert.DoesNotContain(ToolNames.RepoMap, ToolNames.AlwaysApproval);
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "repo_map"));
    }

    [Fact]
    public async Task Renders_the_map_text()
    {
        using var host = new ToolHost();
        host.RepoMapSource.Map = Map();
        var text = await host.Call("repo_map", ("focus", "order"), ("max_chars", 2000));
        Assert.Contains("# Core (src/Core/Core.csproj) net10.0", text);
        Assert.Contains("void Place(Order o)", text);
    }

    [Fact]
    public async Task Failure_and_invalid_budget_become_error_text()
    {
        using var host = new ToolHost();
        host.RepoMapSource.Failure = Error.Of("repo_map.no_csharp", "no C#");
        Assert.StartsWith("ERROR [repo_map.no_csharp]", await host.Call("repo_map"));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("repo_map", ("max_chars", 5)));
    }
}
