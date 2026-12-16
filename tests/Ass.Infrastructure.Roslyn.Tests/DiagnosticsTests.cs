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
