using System.Collections.Immutable;
using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Diagnostics;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// Severity, ordering and analyzer handling of the diagnostics service, on an in-memory solution: the analyzers are
/// handed to the project directly, so a test decides what they report and how they fail.
/// </summary>
public sealed class InMemoryDiagnosticsTests
{
    private const string LibFile = "/mem/Lib/Code.cs";
    private const string LibProject = "/mem/Lib/Lib.csproj";
    private const string Source = """
        namespace Lib;
        public class First
        {
            public void M()
            {
                int unused = 1;
            }
        }
        public class Second
        {
            int broken = "text";
        }
        """;

    private static RoslynDiagnosticsService Service(params AnalyzerReference[] analyzers) => Service(out _, analyzers);

    private static RoslynDiagnosticsService Service(out StubWorkspace ws, params AnalyzerReference[] analyzers)
    {
        var solution = InMemorySolution.Create(
            new InMemoryProject("Lib", LibProject, (LibFile, Source), ("/mem/Lib/Other.cs", "namespace Lib; public class Third { }")) { Analyzers = analyzers },
            new InMemoryProject("App", "/mem/App/App.csproj", ("/mem/App/Program.cs", "namespace App; public class Program { }")) { References = ["Lib"] });
        ws = new StubWorkspace(solution);
        return new RoslynDiagnosticsService(ws, new TestRoot(InMemorySolution.Root), NullLogger<RoslynDiagnosticsService>.Instance);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Lib/Lib.csproj")]
    [InlineData("Lib/Code.cs")]
    public async Task CompilerFindings_KeepTheirSeverity_ErrorsFirst_HiddenOnesLeftOut(string? path)
    {
        var r = await Service().GetDiagnosticsAsync(path, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var error = Assert.Single(r.Value, d => d.Id == "CS0029");
        var warning = Assert.Single(r.Value, d => d.Id == "CS0219");
        Assert.Equal(DiagnosticSeverityLevel.Error, error.Severity);
        Assert.Equal(DiagnosticSeverityLevel.Warning, warning.Severity);
        Assert.Equal(new SourceLocation("Lib/Code.cs", 6, 13, 6, 19), warning.Location);
        Assert.Equal(("Lib/Code.cs", 11), (error.Location!.Path, error.Location.Line));
        Assert.Same(error, r.Value[0]);
        // sorted: every error before every warning, every warning before every note
        Assert.Equal(r.Value.Select(d => d.Severity).OrderByDescending(s => s), r.Value.Select(d => d.Severity));
    }

    [Fact]
    public async Task Scope_DecidesWhatIsAskedOfTheWorkspace()
    {
        var service = Service(out var ws);
        await service.GetDiagnosticsAsync(null, default);
        await service.GetDiagnosticsAsync("Lib/Code.cs", default);
        Assert.Equal([WorkspaceScope.WholeSolution, WorkspaceScope.ProjectContaining(LibFile)], ws.Scopes);
    }

    [Fact]
    public async Task FileScope_ReportsOnlyThatFile()
    {
        var r = await Service().GetDiagnosticsAsync("Lib/Other.cs", default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.DoesNotContain(r.Value, d => d.Id is "CS0029" or "CS0219");
    }

    [Theory]
    [InlineData("Nope/Nope.csproj", "Project 'Nope/Nope.csproj' is not loaded.")]
    [InlineData("Lib/Missing.cs", "File 'Lib/Missing.cs' is not part of the loaded workspace.")]
    public async Task PathThatIsNotLoaded_Fails(string path, string message)
    {
        var r = await Service().GetDiagnosticsAsync(path, default);
        Assert.Equal(Domain.Common.Error.Of("diagnostics.not_in_workspace", message), r.Error);
    }

    [Fact]
    public async Task PathOutsideTheRoot_IsRefused_BeforeTheWorkspaceIsAsked()
    {
        var service = Service(out var ws);
        var r = await service.GetDiagnosticsAsync("../elsewhere/Code.cs", default);
        Assert.Equal("path.outside_root", r.Error!.Code);
        Assert.Equal(0, ws.Acquired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Lib/Lib.csproj")]
    [InlineData("Lib/Code.cs")]
    public async Task AnalyzerFindings_AreReportedNextToTheCompilers(string? path)
    {
        var r = await Service(new InMemoryAnalyzers(new ClassNameAnalyzer())).GetDiagnosticsAsync(path, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var found = r.Value.Where(d => d.Id == ClassNameAnalyzer.Id).ToList();
        // one per class of the scope; App has no analyzers of its own
        Assert.Equal(path == "Lib/Code.cs" ? ["First", "Second"] : ["First", "Second", "Third"], found.Select(d => d.Message).Order());
        Assert.All(found, d => Assert.Equal(DiagnosticSeverityLevel.Info, d.Severity));
        Assert.Single(r.Value, d => d.Id == "CS0029");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Lib/Code.cs")]
    public async Task AnalyzersThatCannotBeLoaded_DoNotCostTheCompilerFindings(string? path)
    {
        var broken = new InMemoryAnalyzers(new ClassNameAnalyzer()) { LoadFailure = new FileNotFoundException("analyzer assembly is gone") };
        var r = await Service(broken).GetDiagnosticsAsync(path, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Single(r.Value, d => d.Id == "CS0029");
        Assert.Single(r.Value, d => d.Id == "CS0219");
        Assert.DoesNotContain(r.Value, d => d.Id == ClassNameAnalyzer.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Lib/Code.cs")]
    public async Task AnalyzerThatThrows_DoesNotCostTheCompilerFindings_NorTheOtherAnalyzers(string? path)
    {
        var r = await Service(new InMemoryAnalyzers(new ThrowingAnalyzer(), new ClassNameAnalyzer())).GetDiagnosticsAsync(path, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Single(r.Value, d => d.Id == "CS0029");
        Assert.Contains(r.Value, d => d.Id == ClassNameAnalyzer.Id && d.Message == "First");
    }

    [Fact]
    public async Task Cancellation_IsThrown_NotTurnedIntoAResult()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().GetDiagnosticsAsync(null, cts.Token));
    }

    // Test doubles handed to a project as instances: not a shipped analyzer package, so no attribute and no release tracking.
#pragma warning disable RS1001, RS2008
    /// <summary>Reports the name of every class, as a note.</summary>
    private sealed class ClassNameAnalyzer : DiagnosticAnalyzer
    {
        public const string Id = "TEST001";
        private static readonly DiagnosticDescriptor Rule = new(Id, "class", "{0}", "Test", DiagnosticSeverity.Info, isEnabledByDefault: true);
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterSymbolAction(c => c.ReportDiagnostic(Diagnostic.Create(Rule, c.Symbol.Locations[0], c.Symbol.Name)), SymbolKind.NamedType);
        }
    }

    private sealed class ThrowingAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Rule = new("TEST002", "boom", "boom", "Test", DiagnosticSeverity.Warning, isEnabledByDefault: true);
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterSyntaxNodeAction(_ => throw new InvalidOperationException("analyzer bug"), SyntaxKind.ClassDeclaration);
        }
    }
#pragma warning restore RS1001, RS2008
}
