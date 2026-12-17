using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

public sealed class NavigationExtendedTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _ws;
    private readonly RoslynCodeNavigation _nav;

    public NavigationExtendedTests()
    {
        var root = new TestRoot(_sln.Root);
        _ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        _nav = new RoslynCodeNavigation(_ws, root, NullLogger<RoslynCodeNavigation>.Instance);
    }

    public void Dispose() { _ws.Dispose(); _sln.Dispose(); }

    private static SymbolRef Q(string name) => new(null, null, null, name);

    [Fact]
    public async Task FindImplementations_OfInterfaceMember_ListsOverridesAndImplementations()
    {
        var r = await _nav.FindImplementationsAsync(Q("Lib.IShape.Area"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value, s => s.Name == "Area" && s.ContainingSymbol == "Lib.ShapeBase");
    }

    [Fact]
    public async Task FindImplementations_OfAbstractMember_ListsOverride_ByPosition()
    {
        var line = File.ReadAllLines(_sln.Path_("Lib/Shapes.cs")).Select((t, i) => (t, i)).First(x => x.t.Contains("abstract double Area"));
        var r = await _nav.FindImplementationsAsync(new SymbolRef("Lib/Shapes.cs", line.i + 1, line.t.IndexOf("Area", StringComparison.Ordinal) + 1, null), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value, s => s.ContainingSymbol == "Lib.Circle");
    }

    [Fact]
    public async Task FindImplementations_OfAbstractClass_ListsDerived()
    {
        var r = await _nav.FindImplementationsAsync(Q("Lib.ShapeBase"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value, s => s.Name == "Circle");
    }

    [Fact]
    public async Task FindImplementations_OfPlainMethod_Fails()
    {
        var r = await _nav.FindImplementationsAsync(Q("App.Program.Run"), default);
        Assert.Equal("symbol.not_overridable", r.Error!.Code);
    }

    [Fact]
    public async Task CallHierarchy_Callers_AndCallees()
    {
        var callers = await _nav.GetCallHierarchyAsync(Q("Lib.IShape.Area"), 1, false, default);
        Assert.True(callers.IsSuccess, callers.Error?.ToString());
        var c = Assert.Single(callers.Value.Entries);
        Assert.Equal("caller", c.Direction);
        Assert.Contains("Program.Run", c.Symbol);
        Assert.Equal("App/Program.cs", c.Location!.Path);

        var callees = await _nav.GetCallHierarchyAsync(Q("App.Program.Run"), 1, true, default);
        Assert.True(callees.IsSuccess, callees.Error?.ToString());
        Assert.Contains(callees.Value.Entries, e => e.Direction == "callee" && e.Symbol.Contains("Circle.Circle"));
        Assert.Contains(callees.Value.Entries, e => e.Direction == "callee" && e.Symbol.Contains("IShape.Area"));
    }

    [Fact]
    public async Task CallHierarchy_NotAMethod_Fails()
    {
        Assert.Equal("symbol.not_a_method", (await _nav.GetCallHierarchyAsync(Q("Lib.Circle"), 1, false, default)).Error!.Code);
    }

    [Fact]
    public async Task SymbolDetails_DescribesMethod()
    {
        var r = await _nav.GetSymbolDetailsAsync(Q("Lib.Circle.Area"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal("Method", r.Value.Kind);
        Assert.Equal("Public", r.Value.Accessibility);
        Assert.Contains("override", r.Value.Modifiers);
        Assert.Equal("Lib.Circle", r.Value.ContainingType);
        Assert.Equal("Lib", r.Value.Namespace);
        Assert.Equal("Lib/Shapes.cs", r.Value.Location!.Path);
        Assert.Contains("Area()", r.Value.Signature);
    }

    [Fact]
    public async Task TypeMembers_OfSourceType_PublicOnlyByDefault()
    {
        var r = await _nav.GetTypeMembersAsync("Lib.Circle", false, false, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value.Members, m => m.Kind == "Constructor");
        Assert.Contains(r.Value.Members, m => m.Signature.Contains("Area()"));
        Assert.DoesNotContain(r.Value.Members, m => m.Signature.Contains("_r"));

        var all = await _nav.GetTypeMembersAsync("Lib.Circle", false, true, default);
        Assert.Contains(all.Value.Members, m => m.Signature.Contains("_r"));

        var inherited = await _nav.GetTypeMembersAsync("Lib.Circle", true, false, default);
        Assert.Contains(inherited.Value.Members, m => m.Signature.Contains("Name") && m.DeclaringType == "Lib.ShapeBase");
    }

    [Fact]
    public async Task TypeMembers_OfMetadataType_FromReferencedAssembly()
    {
        var r = await _nav.GetTypeMembersAsync("System.Text.StringBuilder", false, false, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Contains(r.Value.Members, m => m.Signature.Contains("Append(string"));
    }

    [Fact]
    public async Task TypeMembers_Unknown_Fails()
    {
        Assert.Equal("symbol.not_found", (await _nav.GetTypeMembersAsync("Nope.Missing", false, false, default)).Error!.Code);
    }
}
