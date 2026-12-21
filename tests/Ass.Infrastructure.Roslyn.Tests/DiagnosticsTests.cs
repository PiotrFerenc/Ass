using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Diagnostics;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

public sealed class DiagnosticsTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _ws;
    private readonly RoslynDiagnosticsService _diag;

    public DiagnosticsTests()
    {
        var root = new TestRoot(_sln.Root);
        _ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        _diag = new RoslynDiagnosticsService(_ws, root, NullLogger<RoslynDiagnosticsService>.Instance);
    }

    public void Dispose() { _ws.Dispose(); _sln.Dispose(); }

    [Fact]
    public async Task CleanSolution_HasNoErrors()
    {
        var r = await _diag.GetDiagnosticsAsync(null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.DoesNotContain(r.Value, d => d.Severity == DiagnosticSeverityLevel.Error);
    }

    [Fact]
    public async Task CompileError_IsReportedForFile_WithRelativePath()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        File.AppendAllText(path, "\npublic class Broken { int x = \"text\"; }\n");
        _ws.Invalidate();
        var r = await _diag.GetDiagnosticsAsync("Lib/Shapes.cs", default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var err = Assert.Single(r.Value, d => d.Id == "CS0029");
        Assert.Equal(DiagnosticSeverityLevel.Error, err.Severity);
        Assert.Equal("Lib/Shapes.cs", err.Location!.Path);
    }

    [Fact]
    public async Task CompileError_IsReportedForProjectAndSolution_ErrorsFirst()
    {
        File.AppendAllText(_sln.Path_("Lib/Shapes.cs"), "\npublic class Broken { int x = \"text\"; }\n");
        _ws.Invalidate();
        var proj = await _diag.GetDiagnosticsAsync("Lib/Lib.csproj", default);
        Assert.Contains(proj.Value, d => d.Id == "CS0029");
        var all = await _diag.GetDiagnosticsAsync(null, default);
        Assert.Equal(DiagnosticSeverityLevel.Error, all.Value[0].Severity);
    }

    [Fact]
    public async Task InMemoryWrite_IsVisibleToDiagnostics_WithoutReload()
    {
        await _diag.GetDiagnosticsAsync("Lib/Shapes.cs", default);
        _ws.NotifyFileWritten(_sln.Path_("Lib/Shapes.cs"), "namespace Lib; public class Bad { void M() { Undefined(); } }");
        var r = await _diag.GetDiagnosticsAsync("Lib/Shapes.cs", default);
        Assert.Contains(r.Value, d => d.Id == "CS0103");
    }

    [Fact]
    public async Task UnknownFile_FailsGracefully()
    {
        var r = await _diag.GetDiagnosticsAsync("Lib/DoesNotExist.cs", default);
        Assert.True(r.IsFailure);
    }

    [Fact]
    public async Task Output_IsCapped_WithTruncationMarker()
    {
        var sb = new System.Text.StringBuilder("namespace Lib; public class Many {\n");
        for (var i = 0; i < 300; i++) { sb.Append($"  int f{i} = \"x\";\n"); }
        sb.Append('}');
        File.WriteAllText(_sln.Path_("Lib/Many.cs"), sb.ToString());
        _ws.Invalidate();
        var r = await _diag.GetDiagnosticsAsync("Lib/Many.cs", default);
        Assert.Equal(Mapping.MaxDiagnostics + 1, r.Value.Count);
        Assert.Equal("ASS-TRUNCATED", r.Value[^1].Id);
    }
}

public sealed class MultiTargetDiagnosticsTests : IDisposable
{
    private readonly SampleSolution _sln = new(restore: false);
    private readonly RoslynWorkspaceService _ws;
    private readonly RoslynDiagnosticsService _diag;

    public MultiTargetDiagnosticsTests()
    {
        // Two flavours of Lib without a second targeting pack: "alt" is an alias that also resolves to .NET 10 and only
        // adds the ALT symbol, so the solution holds Lib(net10.0) and Lib(alt) and restores offline like the plain sample.
        File.WriteAllText(_sln.Path_("Lib/Lib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;alt</TargetFrameworks>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'alt'">
                <TargetFrameworkIdentifier>.NETCoreApp</TargetFrameworkIdentifier>
                <TargetFrameworkVersion>v10.0</TargetFrameworkVersion>
                <TargetFrameworkMoniker>.NETCoreApp,Version=v10.0</TargetFrameworkMoniker>
                <DefineConstants>$(DefineConstants);ALT</DefineConstants>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(_sln.Path_("Lib/Flavours.cs"), """
            namespace Lib;
            public class Flavours
            {
                int shared = "text";
            #if ALT
                void OnlyInAlt() { Undefined(); }
            #endif
            }
            """);
        _sln.Restore();
        var root = new TestRoot(_sln.Root);
        _ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        _diag = new RoslynDiagnosticsService(_ws, root, NullLogger<RoslynDiagnosticsService>.Instance);
    }

    public void Dispose() { _ws.Dispose(); _sln.Dispose(); }

    [Fact]
    public async Task WholeSolution_AnalysesOneFlavourPerProjectFile_AndSaysWhichWereLeftOut()
    {
        await using (var lease = await _ws.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            // the fixture really is multi-targeted: the first flavour in solution order is the one that gets analysed
            Assert.Equal(["Lib(net10.0)", "Lib(alt)"], lease.Solution.Projects.Where(p => p.FilePath == _sln.Path_("Lib/Lib.csproj")).Select(p => p.Name));
        }

        var all = await _diag.GetDiagnosticsAsync(null, default);
        Assert.True(all.IsSuccess, all.Error?.ToString());
        Assert.Single(all.Value, d => d.Id == "CS0029");            // shared code: reported once
        Assert.DoesNotContain(all.Value, d => d.Id == "CS0103");    // #if ALT code: that flavour was not compiled
        var note = Assert.Single(all.Value, d => d.Id == RoslynDiagnosticsService.SingleTargetNoteId);
        Assert.Equal(DiagnosticSeverityLevel.Info, note.Severity);
        Assert.Contains("Lib/Lib.csproj", note.Message);
        Assert.Contains("analysed for net10.0 only; not analysed: alt", note.Message);

        await using (var lease = await _ws.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Assert.False(lease.Solution.Projects.Single(p => p.Name == "Lib(alt)").TryGetCompilation(out _));
        }
    }

    [Fact]
    public async Task SingleProject_StillWorks_AndCarriesTheSameNote()
    {
        var proj = await _diag.GetDiagnosticsAsync("Lib/Lib.csproj", default);
        Assert.True(proj.IsSuccess, proj.Error?.ToString());
        Assert.Single(proj.Value, d => d.Id == "CS0029");
        Assert.Single(proj.Value, d => d.Id == RoslynDiagnosticsService.SingleTargetNoteId);

        var app = await _diag.GetDiagnosticsAsync("App/App.csproj", default);
        Assert.True(app.IsSuccess, app.Error?.ToString());
        Assert.DoesNotContain(app.Value, d => d.Id == RoslynDiagnosticsService.SingleTargetNoteId);
    }
}

public sealed class DiagnosticsFlavourSelectionTests
{
    [Fact]
    public void OnePerProjectFile_KeepsTheFirstFlavourInOrder_AndNeverMergesProjectsWithoutAFile()
    {
        (string, string, string?)[] projects =
        [
            ("a8", "A(net8.0)", "/r/A.csproj"), ("b", "B", "/r/B.csproj"), ("a10", "A(net10.0)", "/r/A.csproj"),
            ("x", "Misc", null), ("y", "Misc", null), ("a48", "A(net48)", "/r/A.csproj"),
        ];
        var (selected, skipped) = RoslynDiagnosticsService.OnePerProjectFile(projects);
        Assert.Equal(["a8", "b", "x", "y"], selected);
        var only = Assert.Single(skipped);
        Assert.Equal(("/r/A.csproj", "net8.0"), (only.FilePath, only.Analysed));
        Assert.Equal(["net10.0", "net48"], only.NotAnalysed);
    }

    [Fact]
    public void OnePerProjectFile_SingleTargetedSolution_SkipsNothing()
    {
        var (selected, skipped) = RoslynDiagnosticsService.OnePerProjectFile<string>([("a", "A", "/r/A.csproj"), ("b", "B", "/r/B.csproj")]);
        Assert.Equal(["a", "b"], selected);
        Assert.Empty(skipped);
    }
}
