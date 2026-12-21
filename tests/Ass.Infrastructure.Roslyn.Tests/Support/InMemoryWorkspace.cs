using System.Collections.Immutable;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Roslyn.Tests.Support;

/// <summary>One project of an <see cref="InMemorySolution"/>: documents are (absolute path, source) pairs.</summary>
internal sealed record InMemoryProject(string Name, string? FilePath, params (string Path, string Source)[] Documents)
{
    public string[] References { get; init; } = [];
    public AnalyzerReference[] Analyzers { get; init; } = [];
}

/// <summary>A solution that never touches MSBuild or the disk, for services that only need a <see cref="Solution"/>.</summary>
internal static class InMemorySolution
{
    public const string Root = "/mem";

    public static Solution Create(params InMemoryProject[] projects)
    {
        var ws = new AdhocWorkspace(MefHostServices.DefaultHost);
        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var refs = trusted.Where(p => Path.GetFileNameWithoutExtension(p) is "System.Private.CoreLib" or "System.Runtime")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        var ids = projects.ToDictionary(p => p.Name, _ => ProjectId.CreateNewId());
        foreach (var p in projects)
        {
            var id = ids[p.Name];
            ws.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), p.Name, p.Name, LanguageNames.CSharp, filePath: p.FilePath,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: refs, projectReferences: p.References.Select(r => new ProjectReference(ids[r])),
                analyzerReferences: p.Analyzers,
                documents: p.Documents.Select(d => DocumentInfo.Create(DocumentId.CreateNewId(id), Path.GetFileName(d.Path), filePath: d.Path,
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From(d.Source), VersionStamp.Create()))))));
        }
        return ws.CurrentSolution;
    }
}

/// <summary>
/// A workspace that hands out a fixed solution, or fails the way the test asks. Counts what it was told, so a test
/// can see that a service did (or did not) go to the workspace.
/// </summary>
internal sealed class StubWorkspace : IWorkspaceService
{
    private readonly Solution? _solution;
    private readonly Exception? _failure;

    public StubWorkspace(Solution solution) => _solution = solution;
    public StubWorkspace(Exception failure) => _failure = failure;

    public int Acquired { get; private set; }
    public int Invalidated { get; private set; }
    public List<WorkspaceScope> Scopes { get; } = [];

    public Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct)
    {
        Acquired++;
        Scopes.Add(scope);
        ct.ThrowIfCancellationRequested();
        if (_failure is not null) { throw _failure; }
        return Task.FromResult<IWorkspaceLease>(new StubLease(_solution!));
    }

    public void Prefetch(WorkspaceScope scope) { }
    public void Invalidate() => Invalidated++;
    public void NotifyFileWritten(string absolutePath, string newText) { }
    public void BeginTurn() { }

    private sealed class StubLease(Solution solution) : IWorkspaceLease
    {
        public Solution Solution => solution;
        public Document? FindDocument(string absolutePath) => Solution.Projects.SelectMany(p => p.Documents).FirstOrDefault(d => d.FilePath == absolutePath);
        public Project? FindProject(string absolutePath) =>
            Solution.Projects.FirstOrDefault(p => p.FilePath == absolutePath) ?? FindDocument(absolutePath)?.Project;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Analyzers handed to a project directly, without an assembly on disk; can fail to load like a broken package.</summary>
internal sealed class InMemoryAnalyzers(params DiagnosticAnalyzer[] analyzers) : AnalyzerReference
{
    public Exception? LoadFailure { get; init; }
    public override string? FullPath => null;
    public override object Id { get; } = Guid.NewGuid();
    public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => LoadFailure is null ? [.. analyzers] : throw LoadFailure;
    public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => GetAnalyzers(LanguageNames.CSharp);
}
