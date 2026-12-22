using Ass.Application;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ass.Agent.Tools;

namespace Ass.Agent.Tests;

internal sealed class FakeFileSystem(string root) : IFileSystem
{
    public string Root { get; } = root;
    private string Abs(string p) => Path.Combine(Root, p);
    public Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct)
    {
        if (!File.Exists(Abs(path))) return Task.FromResult(Result<FileContent>.Fail("path.not_found", "No such file: " + path));
        var all = File.ReadAllText(Abs(path));
        var lines = all.Split('\n');
        var skip = (offsetLine ?? 1) - 1;
        var take = maxLines ?? 2000;
        var text = string.Join("\n", lines.Skip(skip).Take(take));
        return Task.FromResult(Result<FileContent>.Ok(new FileContent(path, text, lines.Length, skip + take < lines.Length)));
    }
    public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct) =>
        Task.FromResult(Result<PathKind>.Ok(Directory.Exists(Abs(path)) ? PathKind.Directory : File.Exists(Abs(path)) ? PathKind.File : PathKind.Missing));
    public Task<Result<FileDiff>> PreviewWriteAsync(string path, string newText, CancellationToken ct) =>
        Task.FromResult(Result<FileDiff>.Ok(new FileDiff(path, $"--- {path}\n+++ {path}\n+{newText}", 1, 0)));
    public Task<Result> WriteAsync(string path, string text, CancellationToken ct) { File.WriteAllText(Abs(path), text); return Task.FromResult(Result.Ok()); }
    public Task<Result<FileDiff>> PreviewEditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct) =>
        Task.FromResult(Result<FileDiff>.Ok(new FileDiff(path, $"--- {path}\n+++ {path}\n-{oldText}\n+{newText}", 1, 1)));
    public Task<Result<FileDiff>> EditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        File.WriteAllText(Abs(path), File.ReadAllText(Abs(path)).Replace(oldText, newText));
        return PreviewEditAsync(path, oldText, newText, replaceAll, ct);
    }
    public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Ok([new GlobMatch("a.cs"), new GlobMatch("b.cs")]));
    public Task<Result<IReadOnlyList<GrepMatch>>> GrepAsync(GrepOptions options, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Ok([new GrepMatch("a.cs", 3, "  hit")]));
}

internal sealed class FakePolicy : ICommandPolicy
{
    public Func<string, CommandDecision> Decide { get; set; } = _ => CommandDecision.RequireApproval;
    public CommandEvaluation Evaluate(string command) => new(Decide(command), "policy");
}

internal sealed class FakeShell : IShellRunner
{
    public List<string> Ran { get; } = [];
    public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
    {
        Ran.Add(request.Command);
        return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(0, "out:" + request.Command, false, false, TimeSpan.Zero)));
    }
}

/// <summary>Port fake via DispatchProxy so tests do not depend on result types of methods they never call (contract still evolving).</summary>
internal class PortProxy : System.Reflection.DispatchProxy
{
    public Func<string, object?[]?, object?> Handler { get; set; } = (n, _) => throw new NotSupportedException(n);

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!.Name, args);

    public static T Create<T>(Func<string, object?[]?, object?> handler) where T : class
    {
        var p = Create<T, PortProxy>();
        ((PortProxy)(object)p).Handler = handler;
        return p;
    }
}

internal static class FakeGit
{
    public static IGitService Create() => PortProxy.Create<IGitService>((name, args) => name switch
    {
        "IsRepositoryAsync" => Task.FromResult(true),
        "StatusAsync" => Task.FromResult(Result<GitStatus>.Ok(new GitStatus("main", [new GitStatusEntry("a.cs", "M")]))),
        "DiffAsync" or "DiffPathsAsync" => Task.FromResult(Result<string>.Ok((bool)args![1]! ? "STAGED-DIFF" : "WORKTREE-DIFF")),
        "CommitAsync" => Task.FromResult(Result<string>.Ok("abc123")),
        "CreateBranchAsync" => Task.FromResult(Result.Ok()),
        _ => throw new NotSupportedException(name),
    });
}

internal sealed class FakeCheckpoints
{
    public int Created;
    public ICheckpointService Create() => PortProxy.Create<ICheckpointService>((name, _) =>
    {
        if (name != "CreateAsync") throw new NotSupportedException(name);
        Created++;
        return Task.FromResult(Result<Checkpoint>.Ok(new Checkpoint("c", "l", DateTimeOffset.UtcNow)));
    });
}

internal sealed class FakeNav : ICodeNavigation
{
    public Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<SymbolInfo>>.Ok([
            new SymbolInfo("Foo", "Class", "Ns", "public class Foo", new SourceLocation("Foo.cs", 3, 14, 3, 17)),
            new SymbolInfo("...", "truncated", "", "Output truncated: showing 1 of 5 results. Narrow the query.", null)]));
    public Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef symbol, CancellationToken ct) =>
        Task.FromResult(Result<SymbolInfo>.Fail("symbol.not_found", "No symbol"));
    public Task<Result<IReadOnlyList<ReferenceInfo>>> FindReferencesAsync(SymbolRef symbol, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<ReferenceInfo>>.Ok([
            new ReferenceInfo(new SourceLocation("A.cs", 5, 2, 5, 5), "  new Foo();"),
            new ReferenceInfo(new SourceLocation("", 0, 0, 0, 0), "Output truncated: showing 1 of 9 results. Narrow the query.")]));
    public Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string path, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<OutlineNode>>.Ok([new OutlineNode("Foo", "Class", 3, [new OutlineNode("Bar", "Method", 5, [])])]));
    public Task<Result<IReadOnlyList<SymbolInfo>>> GetTypeHierarchyAsync(SymbolRef type, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<SymbolInfo>>.Ok([]));
    public Task<Result<IReadOnlyList<SymbolInfo>>> FindImplementationsAsync(SymbolRef symbol, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<SymbolInfo>>.Ok([new SymbolInfo("Impl", "Class", "Ns", "Class: Ns.Impl", new SourceLocation("Impl.cs", 4, 14, 4, 18))]));
    public Task<Result<CallHierarchy>> GetCallHierarchyAsync(SymbolRef method, int depth, bool includeCallees, CancellationToken ct) =>
        Task.FromResult(Result<CallHierarchy>.Ok(new CallHierarchy("Ns.Foo.Bar()",
            [new CallEntry(1, "caller", "Ns.Baz.Run()", new SourceLocation("Baz.cs", 9, 5, 9, 8)), new CallEntry(2, "caller", "Ns.Main()", null)], 5)));
    public Task<Result<SymbolDetails>> GetSymbolDetailsAsync(SymbolRef symbol, CancellationToken ct) =>
        Task.FromResult(Result<SymbolDetails>.Ok(new SymbolDetails("Bar", "Method", "public int Bar()", "Public", ["static"], ["Obsolete"], "Does bar.", "Foo", "Ns", "App", new SourceLocation("Foo.cs", 5, 16, 5, 19))));
    public Task<Result<TypeMembers>> GetTypeMembersAsync(string qualifiedTypeName, bool includeInherited, bool includeNonPublic, CancellationToken ct) =>
        Task.FromResult(Result<TypeMembers>.Ok(new TypeMembers(qualifiedTypeName, "Class", "App",
            [new MemberEntry("Method", "public int Bar()", "Public", qualifiedTypeName)], 3)));
}

internal sealed class FakeDiagnostics : IDiagnosticsService
{
    public Task<Result<IReadOnlyList<DiagnosticInfo>>> GetDiagnosticsAsync(string? path, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<DiagnosticInfo>>.Ok([
            new DiagnosticInfo("CS0168", DiagnosticSeverityLevel.Warning, "unused", new SourceLocation("A.cs", 7, 9, 7, 10)),
            new DiagnosticInfo("ASS-TRUNCATED", DiagnosticSeverityLevel.Info, "Output truncated: showing 1 of 400 results. Narrow the query.", null)]));
}

internal sealed class FakeRefactoring : IRefactoringService
{
    private static RefactoringPreview P(string id) => new(id, "Rename Foo to Baz", [new FileDiff("Foo.cs", "--- Foo.cs\n+++ Foo.cs\n-Foo\n+Baz", 1, 1)]);
    public Task<Result<RefactoringPreview>> PreviewRenameAsync(SymbolRef symbol, string newName, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p1")));
    public Task<Result<RefactoringPreview>> PreviewExtractMethodAsync(string path, int startLine, int endLine, string methodName, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Fail("refactoring.unsupported", "contains return"));
    public Task<Result<RefactoringPreview>> PreviewChangeSignatureAsync(SymbolRef method, string newSignature, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p2")));
    public Task<Result<RefactoringPreview>> PreviewOrganizeUsingsAsync(string path, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p3")));
    public Task<Result<RefactoringPreview>> PreviewApplyCodeFixAsync(string path, string diagnosticId, int line, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p4")));
    public Task<Result<RefactoringPreview>> PreviewExtractInterfaceAsync(SymbolRef type, string interfaceName, IReadOnlyList<string>? members, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p5")));
    public Task<Result<RefactoringPreview>> PreviewMoveTypeToFileAsync(string path, string typeName, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p6")));
    public Task<Result<RefactoringPreview>> PreviewRenameFileToTypeAsync(string path, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Fail("refactoring.multiple_types", "several types"));
    public Task<Result<RefactoringPreview>> PreviewMoveFileAsync(string path, string destination, string? newNamespace, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P($"move:{path}:{destination}:{newNamespace}")));
    public Task<Result<RefactoringPreview>> PreviewGenerateTestSkeletonAsync(SymbolRef target, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(P("p7")));
    public Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct) => Task.FromResult(Result<AppliedRefactoring>.Ok(new AppliedRefactoring(previewId, ["Foo.cs"])));
}

internal sealed class FakeSyntax : ISyntaxEditor
{
    public Task<Result<RefactoringPreview>> PreviewReplaceMemberAsync(string path, string memberName, string newMemberSource, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Ok(new("s1", "replace", [new FileDiff(path, "SYNTAX-DIFF", 1, 1)])));
    public Task<Result<RefactoringPreview>> PreviewInsertMemberAsync(string path, string typeName, string memberSource, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Fail("syntax.type_not_found", "x"));
    public Task<Result<RefactoringPreview>> PreviewRemoveMemberAsync(string path, string typeName, string memberName, CancellationToken ct) => Task.FromResult(Result<RefactoringPreview>.Fail("syntax.type_not_found", "x"));
    public Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct) => Task.FromResult(Result<AppliedRefactoring>.Ok(new AppliedRefactoring(previewId, ["Foo.cs"])));
}

/// <summary>Real Mediator container (AddApplication) over fake ports, plus AddAgentTools.</summary>
internal sealed class ToolHost : IDisposable
{
    public TempDir Dir { get; } = new();
    public FakePolicy Policy { get; } = new();
    public FakeShell Shell { get; } = new();
    public FakePathOperations Paths { get; } = new();
    public FakeKnowledgeBase Knowledge { get; } = new();
    public FakeOpenSpec OpenSpec { get; } = new();
    public FakeLessonStore Lessons { get; } = new();
    public FakeRepoMapSource RepoMapSource { get; } = new();
    public FakeCheckpoints Checkpoints { get; } = new();
    public FakeCoverageStore Coverage { get; }
    public ServiceProvider Services { get; }

    public ToolHost(Action<IServiceCollection>? configure = null)
    {
        Coverage = new FakeCoverageStore(Dir.Path);
        var s = new ServiceCollection();
        s.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        s.AddSingleton<IFileSystem>(new FakeFileSystem(Dir.Path));
        s.AddSingleton<IPathOperations>(Paths);
        s.AddSingleton<ICommandPolicy>(Policy);
        s.AddSingleton<IShellRunner>(Shell);
        s.AddSingleton<IKnowledgeBase>(Knowledge);
        s.AddSingleton<IOpenSpec>(OpenSpec);
        s.AddSingleton<ILessonStore>(Lessons);
        s.AddSingleton(FakeGit.Create());
        s.AddSingleton(Checkpoints.Create());
        s.AddSingleton<ICodeNavigation, FakeNav>();
        s.AddSingleton<IRepoMapSource>(RepoMapSource);
        s.AddSingleton<IDiagnosticsService, FakeDiagnostics>();
        s.AddSingleton<IRefactoringService, FakeRefactoring>();
        s.AddSingleton<ICodeGenerators, FakeCodeGenerators>();
        s.AddSingleton<ISyntaxEditor, FakeSyntax>();
        s.AddSingleton<IProjectService, FakeProjectService>();
        s.AddSingleton<ISessionStore>(new MemorySessionStore());
        s.AddSingleton<IProjectMemory, NullProjectMemory>();
        s.AddSingleton<ISettingsProvider, StaticSettingsProvider>();
        s.AddSingleton<ICoverageStore>(Coverage);
        s.AddApplication();
        s.AddAgentTools();
        configure?.Invoke(s);
        Services = s.BuildServiceProvider();
    }

    public IReadOnlyList<AITool> Tools => Services.GetServices<AITool>().ToList();

    public async Task<string> Call(string name, params (string Key, object? Value)[] args)
    {
        var tool = Tools.Single(t => t.Name == name);
        var a = new AIFunctionArguments();
        foreach (var (k, v) in args) a[k] = v;
        var r = await ((AIFunction)tool).InvokeAsync(a);
        return r?.ToString() ?? "";
    }

    public void Dispose() { Services.Dispose(); Dir.Dispose(); }
}

internal sealed class NullProjectMemory : IProjectMemory { public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult<string?>(null); }

internal sealed class StaticSettingsProvider : ISettingsProvider
{
    public Task<Ass.Application.Models.AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(new Ass.Application.Models.AssSettings());
    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => Task.CompletedTask;
    public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Scriptable knowledge base: not configured unless <see cref="Hits"/>/<see cref="Files"/> are set.</summary>
internal sealed class FakeKnowledgeBase : IKnowledgeBase
{
    public bool Configured { get; set; }
    public List<KnowledgeHit> Hits { get; } = [];
    public Dictionary<string, string> Files { get; } = [];
    public List<string> Queries { get; } = [];

    private Error? NotConfigured => Configured ? null : Error.Of("kb.not_configured", "No knowledge base is configured.");

    public Task<Result<KnowledgeSearchResult>> SearchAsync(string query, string? glob, int maxResults, CancellationToken ct)
    {
        Queries.Add($"{query}|{glob}|{maxResults}");
        return Task.FromResult(NotConfigured is { } e ? Result<KnowledgeSearchResult>.Fail(e)
            : Result<KnowledgeSearchResult>.Ok(new KnowledgeSearchResult(Hits.Take(maxResults).ToList(), 12, Hits.Count)));
    }

    public Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct) =>
        Task.FromResult(NotConfigured is { } e ? Result<FileContent>.Fail(e)
            : Files.TryGetValue(path, out var t) ? Result<FileContent>.Ok(new FileContent(path, t, t.Split('\n').Length, false))
            : Result<FileContent>.Fail("file.not_found", $"'{path}' does not exist."));

    public Task<Result<IReadOnlyList<KnowledgeEntry>>> ListAsync(string? path, CancellationToken ct) =>
        Task.FromResult(NotConfigured is { } e ? Result<IReadOnlyList<KnowledgeEntry>>.Fail(e)
            : Result<IReadOnlyList<KnowledgeEntry>>.Ok(Files.Select(f => new KnowledgeEntry(f.Key, f.Value.Length)).ToList()));
}

/// <summary>Scriptable OpenSpec port.</summary>
internal sealed class FakeOpenSpec : IOpenSpec
{
    public OpenSpecOverview Overview { get; set; } = new([], []);
    public List<OpenSpecValidation> Validations { get; } = [];
    public List<string> Archived { get; } = [];

    public Task<Result<OpenSpecOverview>> ListAsync(CancellationToken ct) => Task.FromResult(Result<OpenSpecOverview>.Ok(Overview));

    public Task<Result<IReadOnlyList<OpenSpecValidation>>> ValidateAsync(string? changeId, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<OpenSpecValidation>>.Ok(Validations.Where(v => changeId is null || v.ChangeId == changeId).ToList()));

    public Task<Result<OpenSpecArchiveResult>> ArchiveAsync(string changeId, bool allowOpenTasks, CancellationToken ct)
    {
        Archived.Add($"{changeId}|{allowOpenTasks}");
        return Task.FromResult(Result<OpenSpecArchiveResult>.Ok(new OpenSpecArchiveResult($"openspec/changes/archive/2026-12-19-{changeId}", ["openspec/specs/auth/spec.md"], 1, 2, 0, 0)));
    }
}


/// <summary>In-memory lessons: search returns what the test put in <see cref="Matches"/>.</summary>
internal sealed class FakeLessonStore : ILessonStore
{
    public string DirectoryPath => ".ass/lessons";
    public List<Lesson> Items { get; } = [];
    public List<string> Queries { get; } = [];
    public List<string> Used { get; } = [];
    public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => Task.FromResult<IReadOnlyList<Lesson>>(Items.Where(l => includeRetired || !l.Retired).ToList());
    public Task<Lesson?> GetAsync(string id, CancellationToken ct) => Task.FromResult(Items.FirstOrDefault(l => l.Id == id));
    public Task<Result<LessonSaved>> SaveAsync(LessonDraft d, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct)
    {
        Queries.Add(query);
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = Items.Where(l => !l.Retired).Select(l => new LessonMatch(l, words.Count(w => w.Length > 3 && (l.Title + " " + l.Rule + " " + string.Join(' ', l.Tags)).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(w, StringComparer.OrdinalIgnoreCase)) * 3))
            .Where(m => m.Score >= minScore).OrderByDescending(m => m.Score).Take(max).ToList();
        return Task.FromResult<IReadOnlyList<LessonMatch>>(hits);
    }
    public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) { Used.AddRange(ids); return Task.CompletedTask; }
    public Task<Result> RetireAsync(string id, CancellationToken ct) => Task.FromResult(Result.Ok());
    public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct) => Task.FromResult(Items.FirstOrDefault(l => l.Id == id) is { } l ? Result<Lesson>.Ok(l) : Result<Lesson>.Fail("lessons.not_found", id));
}

internal class FakeLessonStoreBase : Ass.Application.Abstractions.ILessonStore
{
    public string DirectoryPath => ".ass/lessons";
    public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => throw new IOException("disk");
    public Task<Lesson?> GetAsync(string id, CancellationToken ct) => throw new IOException("disk");
    public Task<Result<LessonSaved>> SaveAsync(LessonDraft d, CancellationToken ct) => throw new IOException("disk");
    public Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct) => throw new IOException("disk");
    public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) => throw new IOException("disk");
    public Task<Result> RetireAsync(string id, CancellationToken ct) => throw new IOException("disk");
    public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct) => throw new IOException("disk");
}

internal sealed class FakeRepoMapSource : IRepoMapSource
{
    public Ass.Application.Models.RepoMap? Map { get; set; }
    public Error? Failure { get; set; }
    public Task<Result<Ass.Application.Models.RepoMap>> GetAsync(CancellationToken ct) =>
        Task.FromResult(Failure is { } e ? Result<Ass.Application.Models.RepoMap>.Fail(e) : Result<Ass.Application.Models.RepoMap>.Ok(Map ?? new Ass.Application.Models.RepoMap([])));
}

/// <summary>
/// Coverage store in memory: the stored result is a string, raw reports are whatever a test puts in <see cref="Raw"/>, and a source
/// file's fingerprint is its text in <see cref="Sources"/> (a file that is not there counts as missing).
/// </summary>
internal sealed class FakeCoverageStore(string root) : ICoverageStore
{
    public string? Stored { get; set; }
    public Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);
    public List<(string Name, string Xml)> Raw { get; } = [];
    public List<string> Begun { get; } = [];
    public List<string> Ended { get; } = [];

    public string RootPath { get; } = root;
    public Result<CoverageRunDirectory> BeginRun() { var d = new CoverageRunDirectory(".ass/coverage/run-" + (Begun.Count + 1)); Begun.Add(d.RelativePath); return d; }
    public IReadOnlyList<CoverageRawReport> RawReports(CoverageRunDirectory run) =>
        Raw.Select(r => { var bytes = System.Text.Encoding.UTF8.GetBytes(r.Xml); return new CoverageRawReport(r.Name, bytes.Length, () => new MemoryStream(bytes)); }).ToList();
    public void EndRun(CoverageRunDirectory run) => Ended.Add(run.RelativePath);
    public Task<Result<string?>> LoadAsync(CancellationToken ct) => Task.FromResult(Result<string?>.Ok(Stored));
    public Task<Result> SaveAsync(string content, CancellationToken ct) { Stored = content; return Task.FromResult(Result.Ok()); }
    public SourceStamp? Stamp(string relativePath) => Sources.TryGetValue(relativePath, out var text) ? new SourceStamp(text.Length, 1, text) : null;
    public SourceState Check(string relativePath, SourceStamp stamp, DateTimeOffset measuredAt) =>
        !Sources.TryGetValue(relativePath, out var text) ? SourceState.Missing : text == stamp.Hash ? SourceState.Unchanged : SourceState.Changed;
}
