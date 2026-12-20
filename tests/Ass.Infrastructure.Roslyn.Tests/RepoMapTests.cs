using Ass.Application.Features.Code;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

public sealed class RepoMapTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _ws;
    private readonly RoslynRepoMap _map;

    public RepoMapTests()
    {
        var root = new TestRoot(_sln.Root);
        _ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        _map = new RoslynRepoMap(_ws, root, NullLogger<RoslynRepoMap>.Instance);
    }

    public void Dispose() { _ws.Dispose(); _sln.Dispose(); }

    [Fact]
    public async Task Builds_projects_types_and_member_signatures()
    {
        var r = await _map.GetAsync(default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var app = r.Value.Projects.Single(p => p.Name == "App");
        Assert.Equal("net10.0", app.TargetFramework);
        Assert.Equal(["Lib"], app.References);
        var lib = r.Value.Projects.Single(p => p.Name == "Lib");
        var circle = lib.Files.SelectMany(f => f.Types).Single(t => t.Name == "Circle");
        Assert.Equal("public class Circle : ShapeBase", circle.Signature);
        Assert.Contains("Circle(double r)", circle.Members);
        Assert.Contains("override double Area()", circle.Members);
        Assert.DoesNotContain(circle.Members, m => m.Contains("_r"));
        var text = RepoMapRenderer.Render(r.Value, null, "shape", 6000);
        Assert.Contains("Lib/Shapes.cs", text);
    }

    [Fact]
    public async Task Is_cached_until_the_workspace_changes_then_rebuilt()
    {
        var first = (await _map.GetAsync(default)).Value;
        Assert.Same(first, (await _map.GetAsync(default)).Value);

        var file = _sln.Path_("Lib/Shapes.cs");
        _ws.NotifyFileWritten(file, File.ReadAllText(file) + "\npublic class Added { public int X; }\n");
        var second = (await _map.GetAsync(default)).Value;
        Assert.NotSame(first, second);
        Assert.Contains(second.Projects.SelectMany(p => p.Files).SelectMany(f => f.Types), t => t.Name == "Added");
        // only the edited file was collected again
        Assert.Same(first.Projects.Single(p => p.Name == "App").Files[0].Types, second.Projects.Single(p => p.Name == "App").Files[0].Types);
        Assert.NotSame(first.Projects.Single(p => p.Name == "Lib").Files[0].Types, second.Projects.Single(p => p.Name == "Lib").Files[0].Types);

        _ws.Invalidate();
        Assert.NotSame(second, (await _map.GetAsync(default)).Value);
    }

    [Fact]
    public async Task Missing_solution_gives_a_clear_error()
    {
        using var empty = new SampleSolution(restore: false);
        foreach (var f in Directory.GetFiles(empty.Root, "*.slnx")) File.Delete(f);
        foreach (var f in Directory.GetFiles(empty.Root, "*.csproj", SearchOption.AllDirectories)) File.Delete(f);
        var root = new TestRoot(empty.Root);
        using var ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        var r = await new RoslynRepoMap(ws, root, NullLogger<RoslynRepoMap>.Instance).GetAsync(default);
        Assert.True(r.IsFailure);
        Assert.False(string.IsNullOrWhiteSpace(r.Error!.Message));
    }
}
