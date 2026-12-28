using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

public sealed class NavigationTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _ws;
    private readonly RoslynCodeNavigation _nav;

    public NavigationTests()
    {
        var root = new TestRoot(_sln.Root);
        _ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        _nav = new RoslynCodeNavigation(_ws, root, NullLogger<RoslynCodeNavigation>.Instance);
    }

    public void Dispose() { _ws.Dispose(); _sln.Dispose(); }

    [Fact]
    public async Task FindSymbols_FindsTypesAndMembers()
    {
        var r = await _nav.FindSymbolsAsync("Circle", default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var circle = Assert.Single(r.Value, s => s.Name == "Circle" && s.Kind == "Class");
        Assert.Equal("Lib/Shapes.cs", circle.Location!.Path);
    }

    [Fact]
    public async Task FindSymbols_EmptyQuery_Fails()
    {
        Assert.True((await _nav.FindSymbolsAsync(" ", default)).IsFailure);
    }

    [Fact]
    public async Task GoToDefinition_FromUsageInOtherProject()
    {
        // Program.cs line 9: "IShape s = new Circle(2);" -> column of Circle
        var line = File.ReadAllLines(_sln.Path_("App/Program.cs"))[8];
        var col = line.IndexOf("Circle", StringComparison.Ordinal) + 1;
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("App/Program.cs", 9, col, null), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal("Lib/Shapes.cs", r.Value.Location!.Path);
    }

    [Fact]
    public async Task GoToDefinition_ByQualifiedName()
    {
        var r = await _nav.GoToDefinitionAsync(new SymbolRef(null, null, null, "Lib.Circle.Area"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal("Area", r.Value.Name);
    }

    [Fact]
    public async Task GoToDefinition_UnknownName_Fails()
    {
        var r = await _nav.GoToDefinitionAsync(new SymbolRef(null, null, null, "Lib.Nope"), default);
        Assert.Equal("symbol.not_found", r.Error!.Code);
    }

    [Fact]
    public async Task GoToDefinition_PathOutsideRoot_Fails()
    {
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("../../etc/passwd", 1, 1, null), default);
        Assert.False(r.IsSuccess);
    }

    [Fact]
    public async Task FindReferences_AcrossProjects()
    {
        var r = await _nav.FindReferencesAsync(new SymbolRef(null, null, null, "Lib.Circle"), null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value.Items, x => x.Location.Path == "App/Program.cs" && x.LineText.Contains("new Circle"));
    }

    [Fact]
    public async Task Outline_ListsTypesAndMembers_WithoutWorkspace()
    {
        var r = await _nav.GetOutlineAsync("Lib/Shapes.cs", default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var ns = Assert.Single(r.Value);
        Assert.Equal("Lib", ns.Name);
        var circle = Assert.Single(ns.Children, c => c.Name == "Circle");
        Assert.Contains(circle.Children, c => c.Kind == "Constructor" && c.Name == "Circle(double)");
        Assert.Contains(circle.Children, c => c.Kind == "Method" && c.Name == "Area()");
        Assert.False(_ws.HasLoadedState);
    }

    [Fact]
    public async Task Outline_MissingFile_Fails()
    {
        Assert.Equal("file.not_found", (await _nav.GetOutlineAsync("Lib/Nope.cs", default)).Error!.Code);
    }

    [Fact]
    public async Task TypeHierarchy_ShowsBaseInterfacesAndDerived()
    {
        var r = await _nav.GetTypeHierarchyAsync(new SymbolRef(null, null, null, "Lib.ShapeBase"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value, s => s.Signature!.StartsWith("interface:") && s.Name == "IShape");
        Assert.Contains(r.Value, s => s.Signature!.StartsWith("derived:") && s.Name == "Circle");
    }

    [Fact]
    public async Task TypeHierarchy_OfInterface_ListsImplementations()
    {
        var r = await _nav.GetTypeHierarchyAsync(new SymbolRef(null, null, null, "Lib.IShape"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value, s => s.Name == "ShapeBase");
    }

    [Fact]
    public async Task NoSolution_ReturnsFailedResult_NotException()
    {
        var empty = Path.Combine(Path.GetTempPath(), "ass-nav-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var root = new TestRoot(empty);
            using var ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
            var nav = new RoslynCodeNavigation(ws, root, NullLogger<RoslynCodeNavigation>.Instance);
            var r = await nav.FindSymbolsAsync("X", default);
            Assert.Equal("workspace.no_solution", r.Error!.Code);
        }
        finally { Directory.Delete(empty, true); }
    }
}
