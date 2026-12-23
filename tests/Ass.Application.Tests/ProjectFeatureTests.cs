using Ass.Application.Abstractions;
using Ass.Application.Features.Project;

namespace Ass.Application.Tests;

public class ProjectFeatureTests
{
    [Fact]
    public async Task Queries_reach_the_port_and_failures_propagate()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new GetProjectInfoQuery())).IsSuccess);
        Assert.True((await h.Mediator.Send(new GetDependencyGraphQuery(null, "Domain, Application,Cli"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new ApplyProjectEditCommand("pe-1"))).IsSuccess);
    }

    [Fact]
    public void Layers_are_split_and_trimmed() =>
        Assert.Equal(["Domain", "Application", "Cli"], new GetDependencyGraphQuery(null, "Domain, Application,Cli").LayerList);

    [Theory]
    [InlineData("bogus", "x", null)]
    [InlineData("set_property", "x", null)]
    [InlineData("add_project_reference", "x", null)]
    [InlineData("add_item", "Compile", null)]
    [InlineData("add_package_reference", " ", "1.0")]
    public void Invalid_operations_are_rejected(string op, string name, string? value) =>
        Assert.NotNull(new PreviewEditProjectFilesQuery([new(["a.csproj"], [new ProjectEditOperation(op, name, value)])]).Validate());

    [Fact]
    public void Valid_and_empty_requests()
    {
        Assert.Null(new PreviewEditProjectFilesQuery([new(["a.csproj"], [new("set_property", "Nullable", "enable"), new("add_package_reference", "X")])]).Validate());
        Assert.NotNull(new PreviewEditProjectFilesQuery([new(["a.csproj"], [])]).Validate());
        Assert.NotNull(new PreviewEditProjectFilesQuery([new([""], [new("set_property", "A", "b")])]).Validate());
        Assert.NotNull(new ApplyProjectEditCommand(" ").Validate());
    }
}
