using System.Collections.Immutable;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Roslyn.Tests.Support;

/// <summary>
/// An in-memory solution for the name resolver: Lib, App (references Lib), Other (references nothing of ours), in
/// that order. Nothing is compiled until a test asks, so <see cref="Project.TryGetCompilation"/> tells which projects
/// a lookup paid for.
/// </summary>
internal static class ResolverSolution
{
    public const string LibSource = """
        namespace Lib;
        public class Widget
        {
            public void Run() { }
            public void Over(int a) { }
            public void Over(string a) { }
            public class Inner { }
        }
        public class Box<T> { }
        public class Dup { }
        """;

    public static Solution Create(AnalyzerReference? otherAnalyzers = null)
    {
        var ws = new AdhocWorkspace(MefHostServices.DefaultHost);
        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var refs = trusted.Where(p => Path.GetFileNameWithoutExtension(p) is "System.Private.CoreLib" or "System.Runtime")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        var lib = ProjectId.CreateNewId();
        var app = ProjectId.CreateNewId();
        var other = ProjectId.CreateNewId();
        ws.AddProject(Info(lib, "Lib", refs, [], LibSource));
        ws.AddProject(Info(app, "App", refs, [new ProjectReference(lib)], "namespace App; public class Program { public Lib.Widget W = new(); }"));
        ws.AddProject(Info(other, "Other", refs, [], "namespace Lib; public class Dup { } public class Lonely { }",
            otherAnalyzers is null ? [] : [otherAnalyzers]));
        return ws.CurrentSolution;
    }

    public static Project ProjectNamed(this Solution solution, string name) => solution.Projects.Single(p => p.Name == name);

    /// <summary>Names of the projects whose compilation has been built so far.</summary>
    public static string[] Compiled(this Solution solution) =>
        [.. solution.Projects.Where(p => p.TryGetCompilation(out _)).Select(p => p.Name)];

    private static ProjectInfo Info(ProjectId id, string name, IEnumerable<MetadataReference> refs, IEnumerable<ProjectReference> projectRefs,
        string source, IEnumerable<AnalyzerReference>? analyzers = null) =>
        ProjectInfo.Create(id, VersionStamp.Create(), name, name, LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences: refs, projectReferences: projectRefs, analyzerReferences: analyzers,
            documents: [DocumentInfo.Create(DocumentId.CreateNewId(id), name + ".cs", filePath: "/mem/" + name + "/" + name + ".cs",
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create())))]);
}

/// <summary>A lease over a fixed solution snapshot.</summary>
internal sealed class FixedLease(Solution solution) : IWorkspaceLease
{
    public Solution Solution { get; set; } = solution;
    public Document? FindDocument(string absolutePath) => Solution.Projects.SelectMany(p => p.Documents).FirstOrDefault(d => d.FilePath == absolutePath);
    public Project? FindProject(string absolutePath) => FindDocument(absolutePath)?.Project;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A source generator handed to a project directly, without an assembly on disk.</summary>
internal sealed class GeneratorReference(ISourceGenerator generator) : AnalyzerReference
{
    public override string? FullPath => null;
    public override object Id { get; } = Guid.NewGuid();
    public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
    public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
    public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => [generator];
}

/// <summary>Declares <c>Gen.Made</c>, a type that exists in no document of the project.</summary>
internal sealed class MadeTypeGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterPostInitializationOutput(c => c.AddSource("Made.g.cs", "namespace Gen { public class Made { public class Nested { } } }"));
}
