using Microsoft.Extensions.DependencyInjection;
using System.Collections.Immutable;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Refactoring.Tests;

internal sealed class TestRoot(string root) : IWorkspaceRoot
{
    public string RootPath { get; } = Path.GetFullPath(root);
    public Result<string> Resolve(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(RootPath, path));
        return full.StartsWith(RootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal) || full == RootPath
            ? full : Result<string>.Fail("path.outside_root", "outside");
    }
    public string ToRelative(string absolutePath) => Path.GetRelativePath(RootPath, absolutePath).Replace('\\', '/');
}

/// <summary>IWorkspaceService backed by AdhocWorkspace; builds a fresh workspace from disk on every Acquire.</summary>
internal sealed class FakeWorkspaceService(string root) : IWorkspaceService
{
    public List<(string Path, string Text)> Notified { get; } = [];
    public ImmutableArray<DiagnosticAnalyzer> Analyzers { get; set; } = [];
    public bool MultiProject { get; set; }
    /// <summary>Like the real workspace: a text that was reported replaces the one loaded from disk.</summary>
    public bool KeepsReportedTexts { get; set; }
    /// <summary>Parse options of every project (language version); null = the compiler's default.</summary>
    public Microsoft.CodeAnalysis.CSharp.CSharpParseOptions? ParseOptions { get; set; }
    public List<(string From, string To)> References { get; } = [];

    public WorkspaceScope? LastScope { get; private set; }

    public Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct)
    {
        LastScope = scope;
        var ws = new AdhocWorkspace(MefHostServices.DefaultHost);
        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var refs = trusted.Where(p => Path.GetFileNameWithoutExtension(p) is "System.Private.CoreLib" or "System.Runtime" or "System.Console" or "System.Collections" or "System.Linq")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        var analyzerRefs = Analyzers.IsDefaultOrEmpty ? [] : new AnalyzerReference[] { new AnalyzerImageReference(Analyzers) };
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        // Default: one project "P" with all files. MultiProject: one project per top-level directory (name = directory).
        var groups = MultiProject
            ? files.GroupBy(f => Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar)[0]).ToDictionary(g => g.Key, g => g.ToList())
            : new Dictionary<string, List<string>> { ["P"] = files };
        var ids = groups.Keys.ToDictionary(k => k, _ => ProjectId.CreateNewId());
        foreach (var (name, list) in groups.OrderBy(g => g.Key.Contains("Tests", StringComparison.Ordinal)))
        {
            var pid = ids[name];
            var docs = list.Select(f =>
            {
                var bytes = File.ReadAllBytes(f);
                var decoded = KeepsReportedTexts && Notified.FindLast(n => n.Path == f).Text is { } reported ? reported : Internal.Decode(bytes);
                return DocumentInfo.Create(DocumentId.CreateNewId(pid), Path.GetFileName(f), filePath: f,
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From(decoded), VersionStamp.Create())));
            }).ToList();
            var projectRefs = References.Where(r => r.From == name && ids.ContainsKey(r.To)).Select(r => new ProjectReference(ids[r.To])).ToList();
            var projectMetadata = name.Contains("Tests", StringComparison.Ordinal)
                ? refs.Append(MetadataReference.CreateFromFile(typeof(Xunit.FactAttribute).Assembly.Location)).ToList()
                : refs;
            var info = ProjectInfo.Create(pid, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                filePath: MultiProject ? Path.Combine(root, name, name + ".csproj") : null, metadataReferences: projectMetadata,
                compilationOptions: new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: ParseOptions,
                documents: docs, projectReferences: projectRefs, analyzerReferences: analyzerRefs);
            ws.AddProject(info);
        }
        return Task.FromResult<IWorkspaceLease>(new Lease(ws));
    }

    public void Prefetch(WorkspaceScope scope) { }
    public void Invalidate() => Invalidations++;
    public void NotifyFileWritten(string absolutePath, string newText) => Notified.Add((absolutePath, newText));
    public List<(string From, string To)> Renamed { get; } = [];
    public int Invalidations { get; private set; }
    public void NotifyFileRenamed(string fromAbsolutePath, string toAbsolutePath) => Renamed.Add((fromAbsolutePath, toAbsolutePath));
    public void BeginTurn() { }

    private sealed class Lease(AdhocWorkspace ws) : IWorkspaceLease
    {
        public Solution Solution => ws.CurrentSolution;
        public Document? FindDocument(string absolutePath) => Solution.Projects.SelectMany(p => p.Documents).FirstOrDefault(d => d.FilePath == absolutePath);
        public Project? FindProject(string absolutePath) => FindDocument(absolutePath)?.Project ?? Solution.Projects.FirstOrDefault(p => p.FilePath == absolutePath);
        public ValueTask DisposeAsync() { ws.Dispose(); return ValueTask.CompletedTask; }
    }

    private static class Internal
    {
        public static string Decode(byte[] b)
        {
            var skip = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(b, skip, b.Length - skip);
        }
    }
}

/// <summary>The one-entry forms, for the many tests that are about a single edit.</summary>
internal static class SingleEntry
{
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewReplaceMemberAsync(this ISyntaxEditor ed, string path, string member, string source, CancellationToken ct) =>
        ed.PreviewEditMembersAsync([new(MemberEdit.Replace, path, null, member, source)], ct);
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewInsertMemberAsync(this ISyntaxEditor ed, string path, string type, string source, CancellationToken ct) =>
        ed.PreviewEditMembersAsync([new(MemberEdit.Insert, path, type, null, source)], ct);
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewRemoveMemberAsync(this ISyntaxEditor ed, string path, string type, string member, CancellationToken ct) =>
        ed.PreviewEditMembersAsync([new(MemberEdit.Remove, path, type, member)], ct);
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewOrganizeUsingsAsync(this IRefactoringService svc, string path, CancellationToken ct) => svc.PreviewOrganizeUsingsAsync([path], ct);
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewRenameAsync(this IRefactoringService svc, Application.Models.SymbolRef symbol, string newName, CancellationToken ct) =>
        svc.PreviewRenameAsync([new(symbol, newName)], ct);
    public static Task<Result<Application.Models.AppliedRefactoring>> ApplyAsync(this IRefactoringService svc, string previewId, CancellationToken ct) => svc.ApplyAsync([previewId], ct);
    public static Task<Result<Application.Models.AppliedRefactoring>> ApplyAsync(this Internal.ChangeApplier applier, string previewId, CancellationToken ct) => applier.ApplyAsync([previewId], ct);
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewMoveFileAsync(this IRefactoringService svc, string path, string destination, string? newNamespace, CancellationToken ct) =>
        svc.PreviewMoveFilesAsync([new(path, destination, newNamespace)], ct);
    public static Task<Result<Application.Models.RefactoringPreview>> PreviewMoveTypeToFileAsync(this IRefactoringService svc, string path, string type, CancellationToken ct) => svc.PreviewMoveTypesToFilesAsync(path, [type], ct);
}

internal sealed class Fixture : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "ass-refac-" + Guid.NewGuid().ToString("N"));
    public FakeWorkspaceService Workspace { get; }
    public TestRoot Root { get; }
    public IRefactoringService Refactoring { get; }
    public ISyntaxEditor Syntax { get; }
    public ICodeGenerators Generators { get; }
    public IRefactoringTurnReset Reset { get; }

    public Fixture()
    {
        Directory.CreateDirectory(Dir);
        Workspace = new FakeWorkspaceService(Dir);
        Root = new TestRoot(Dir);
        var sc = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        sc.AddSingleton<IWorkspaceService>(Workspace);
        sc.AddSingleton<IWorkspaceRoot>(Root);
        sc.AddRefactoringInfrastructure();
        var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(sc);
        Refactoring = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IRefactoringService>(provider);
        Reset = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IRefactoringTurnReset>(provider);
        Syntax = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ISyntaxEditor>(provider);
        Generators = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ICodeGenerators>(provider);
    }

    public string Write(string name, string text, Encoding? enc = null)
    {
        var path = Path.Combine(Dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, (enc ?? new UTF8Encoding(false)).GetPreamble().Concat((enc ?? new UTF8Encoding(false)).GetBytes(text)).ToArray());
        return path;
    }

    public string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));
    public void Dispose() { try { Directory.Delete(Dir, true); } catch { } }
}
