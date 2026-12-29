using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

internal sealed class FakeFileSystem : IFileSystem
{
    public List<string> Calls { get; } = [];
    public Error? Fail { get; set; }
    public bool Throw { get; set; }
    private Result<T> R<T>(string call, T value) { if (Throw) throw new InvalidOperationException("secret detail"); Calls.Add(call); return Fail is null ? Result<T>.Ok(value) : Result<T>.Fail(Fail); }
    private static readonly FileDiff Diff = new("a.cs", "@@", 1, 0);
    public Task<Result<FileContent>> ReadAsync(string path, int? o, int? m, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(R("read:" + path, new FileContent(path, "x", 1, false))); }
    /// <summary>What a path points at; null means every path is a file.</summary>
    public Func<string, PathKind>? ExistsFor { get; set; }
    public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(R("exists:" + path, ExistsFor?.Invoke(path) ?? PathKind.File)); }
    public Task<Result<FileDiff>> PreviewWriteAsync(string path, string t, CancellationToken ct) => Task.FromResult(R("previewwrite", Diff));
    public Task<Result> WriteAsync(string path, string t, CancellationToken ct) { Calls.Add("write"); return Task.FromResult(Fail is null ? Result.Ok() : Result.Fail(Fail)); }
    public Task<Result<FileDiff>> PreviewEditAsync(string p, string o, string n, bool a, CancellationToken ct) => Task.FromResult(R("previewedit", Diff));
    public Task<Result<FileDiff>> EditAsync(string p, string o, string n, bool a, CancellationToken ct) => Task.FromResult(R("edit", Diff));
    public Task<Result<IReadOnlyList<FileDiff>>> PreviewEditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct) => Task.FromResult(R<IReadOnlyList<FileDiff>>("previeweditmany", [Diff]));
    public Task<Result<IReadOnlyList<FileDiff>>> EditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct) => Task.FromResult(R<IReadOnlyList<FileDiff>>("editmany", [Diff]));
    /// <summary>Paths a glob finds; null means one file ("a.cs") for every pattern.</summary>
    public Func<string, IReadOnlyList<string>>? GlobFor { get; set; }
    public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct) =>
        Task.FromResult(R<IReadOnlyList<GlobMatch>>("glob:" + pattern, (GlobFor?.Invoke(pattern) ?? ["a.cs"]).Select(g => new GlobMatch(g)).ToList()));
    public Task<Result<GrepResult>> GrepAsync(GrepOptions o, CancellationToken ct) => Task.FromResult(R("grep", new GrepResult([new GrepMatch("a.cs", 1, "t")], [new GrepFile("a.cs", 1, ".")])));
}

internal sealed class FakePolicy(CommandDecision decision = CommandDecision.Allow) : ICommandPolicy
{
    public CommandEvaluation Evaluate(string command) => new(decision, decision == CommandDecision.Deny ? "nope" : null);
}

internal sealed class FakeShell : IShellRunner
{
    public int Runs { get; private set; }
    public ShellRequest? Last { get; private set; }
    public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct)
    { Runs++; Last = r; return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(0, "out", false, false, TimeSpan.Zero))); }
}

internal sealed class FakeBackgroundShell : IBackgroundShell
{
    public Result<BackgroundProcess> Start(string command, string? workingDirectory) => new BackgroundProcess("p1", command, true, null, DateTimeOffset.UnixEpoch);
    public IReadOnlyList<BackgroundProcess> List() => [];
    public Task<Result<BackgroundOutput>> ReadAsync(string id, TimeSpan wait, string? until, CancellationToken ct) => Task.FromResult(Result<BackgroundOutput>.Fail("process.not_found", id));
    public Task<Result<BackgroundOutput>> StopAsync(string id, CancellationToken ct) => ReadAsync(id, default, null, ct);
}

internal sealed class FakeGit : IGitService
{
    public Error? Fail { get; set; }
    private Task<Result<T>> R<T>(T v) => Task.FromResult(Fail is null ? Result<T>.Ok(v) : Result<T>.Fail(Fail));
    public Task<bool> IsRepositoryAsync(CancellationToken ct) => Task.FromResult(true);
    public Task<Result<GitInitResult>> InitAsync(CancellationToken ct) => R(new GitInitResult(false, "abc123", ["secret.env"]));
    public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => R(new GitStatus("main", []));
    public Task<Result<string>> DiffAsync(string? p, bool s, CancellationToken ct) => R("diff");
    public Task<Result<string>> DiffAllAsync(CancellationToken ct) => R("all");
    public List<IReadOnlyList<string>> DiffPathsCalls { get; } = [];
    public Task<Result<string>> DiffPathsAsync(IReadOnlyList<string> p, bool s, CancellationToken ct) { DiffPathsCalls.Add(p); return R("diff"); }
    public Task<Result<string>> CommitAsync(string m, IReadOnlyList<string>? p, CancellationToken ct) => R("abc123");
    public Task<Result> CreateBranchAsync(string n, CancellationToken ct) => Task.FromResult(Fail is null ? Result.Ok() : Result.Fail(Fail));
}

internal sealed class NoWorktrees : IWorktreeService
{
    public Task<Result<Worktree>> CreateAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<WorktreeChange>> CollectAsync(Worktree worktree, CancellationToken ct) => throw new NotSupportedException();
    public Task RemoveAsync(Worktree worktree) => throw new NotSupportedException();
    public Task<Result<string>> PreviewAsync(IReadOnlyList<string> changeIds, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> changeIds, CancellationToken ct) => throw new NotSupportedException();
    public void Clear() { }
}

internal sealed class FakeCheckpoints : ICheckpointService
{
    public int Created { get; private set; }
    public bool Fail { get; set; }
    public bool Throw { get; set; }
    public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct)
    {
        Created++;
        if (Throw) throw new InvalidOperationException("boom");
        return Task.FromResult(Fail ? Result<Checkpoint>.Fail("git.no_repo", "no repo") : Result<Checkpoint>.Ok(new Checkpoint("c1", label, DateTimeOffset.UnixEpoch)));
    }
    public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<Checkpoint>>.Ok([new Checkpoint("c1", "l", DateTimeOffset.UnixEpoch)]));
    public Task<Result<RestoreReport>> RestoreAsync(string id, CancellationToken ct) => Task.FromResult(Fail ? Result<RestoreReport>.Fail("checkpoint.not_found", "x") : Result<RestoreReport>.Ok(new RestoreReport(1, 0, [])));
}

internal sealed class FakeNav : ICodeNavigation
{
    public Error? Fail { get; set; }
    private Task<Result<T>> R<T>(T v) => Task.FromResult(Fail is null ? Result<T>.Ok(v) : Result<T>.Fail(Fail));
    private static readonly SymbolInfo Sym = new("A", "Class", "N", null, null);
    public List<string> SymbolQueries { get; } = [];
    public Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string q, CancellationToken ct) { SymbolQueries.Add(q); return R<IReadOnlyList<SymbolInfo>>([Sym]); }
    public Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef s, CancellationToken ct) => R(Sym);
    public List<SymbolSearch> Searches { get; } = [];
    public Task<Result<IReadOnlyList<SymbolMatches>>> SearchSymbolsAsync(SymbolSearch s, CancellationToken ct) { Searches.Add(s); return R<IReadOnlyList<SymbolMatches>>([]); }
    public Task<Result<ReferenceList>> FindReferencesAsync(SymbolRef s, string? within, CancellationToken ct) => R(new ReferenceList("A", 0, 0, [], Distribution.Empty));
    public Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string p, CancellationToken ct) => R<IReadOnlyList<OutlineNode>>([]);
    public Task<Result<IReadOnlyList<SymbolInfo>>> GetTypeHierarchyAsync(SymbolRef t, CancellationToken ct) => R<IReadOnlyList<SymbolInfo>>([Sym]);
    public Task<Result<IReadOnlyList<SymbolInfo>>> FindImplementationsAsync(SymbolRef s, CancellationToken ct) => R<IReadOnlyList<SymbolInfo>>([Sym]);
    public int LastDepth { get; private set; }
    public Task<Result<CallHierarchy>> GetCallHierarchyAsync(SymbolRef m, int depth, bool callees, CancellationToken ct) { LastDepth = depth; return R(new CallHierarchy("A.M()", [], 0)); }
    public Task<Result<SymbolDetails>> GetSymbolDetailsAsync(SymbolRef s, CancellationToken ct) => R(new SymbolDetails("A", "Class", "class A", "Public", [], [], null, null, "N", null, null));
    public Task<Result<TypeMembers>> GetTypeMembersAsync(string t, bool inh, bool nonPublic, CancellationToken ct) => R(new TypeMembers(t, "Class", null, [], 0));
}

internal sealed class FakeDiagnostics : IDiagnosticsService
{
    public Error? Fail { get; set; }
    public Task<Result<IReadOnlyList<DiagnosticInfo>>> GetDiagnosticsAsync(string? p, CancellationToken ct) =>
        Task.FromResult(Fail is null ? Result<IReadOnlyList<DiagnosticInfo>>.Ok([new DiagnosticInfo("CS0", DiagnosticSeverityLevel.Error, "m", null)]) : Result<IReadOnlyList<DiagnosticInfo>>.Fail(Fail));
}

internal sealed class FakeRefactoring : IRefactoringService
{
    public Error? Fail { get; set; }
    private Task<Result<RefactoringPreview>> P() => Task.FromResult(Fail is null ? Result<RefactoringPreview>.Ok(new RefactoringPreview("p1", "d", [])) : Result<RefactoringPreview>.Fail(Fail));
    public Task<Result<RefactoringPreview>> PreviewRenameAsync(IReadOnlyList<SymbolRename> renames, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewExtractMethodAsync(string p, int a, int b, string m, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewChangeSignatureAsync(SymbolRef m, string s, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewOrganizeUsingsAsync(IReadOnlyList<string> p, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewApplyCodeFixAsync(string p, string d, int? l, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewExtractInterfaceAsync(SymbolRef t, string n, IReadOnlyList<string>? m, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewMoveTypesToFilesAsync(string p, IReadOnlyList<string> t, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewRenameFileToTypeAsync(string p, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewMoveFilesAsync(IReadOnlyList<FileMove> m, CancellationToken ct) => P();
    public Task<Result<RefactoringPreview>> PreviewGenerateTestSkeletonAsync(SymbolRef t, CancellationToken ct) => P();
    public Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        Task.FromResult(Fail is null ? Result<AppliedRefactoring>.Ok(new AppliedRefactoring(ids[0], ["a.cs"])) : Result<AppliedRefactoring>.Fail(Fail));
}

internal sealed class FakeSyntaxEditor : ISyntaxEditor
{
    public Error? Fail { get; set; }
    private Task<Result<RefactoringPreview>> P() => Task.FromResult(Fail is null ? Result<RefactoringPreview>.Ok(new RefactoringPreview("p2", "d", [])) : Result<RefactoringPreview>.Fail(Fail));
    public Task<Result<RefactoringPreview>> PreviewEditMembersAsync(IReadOnlyList<MemberEdit> e, CancellationToken ct) => P();
    public Task<Result<AppliedRefactoring>> ApplyAsync(string id, CancellationToken ct) =>
        Task.FromResult(Fail is null ? Result<AppliedRefactoring>.Ok(new AppliedRefactoring(id, ["a.cs"])) : Result<AppliedRefactoring>.Fail(Fail));
}

internal sealed class FakeMemory(string? text) : IProjectMemory { public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult(text); }

internal sealed class FakeSessions : ISessionStore
{
    public Task SaveAsync(SessionMeta m, string s, CancellationToken ct) => Task.CompletedTask;
    public Task<(SessionMeta Meta, string Serialized)?> LoadAsync(string id, CancellationToken ct) => Task.FromResult<(SessionMeta, string)?>(null);
    public Task<IReadOnlyList<SessionMeta>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionMeta>>([new SessionMeta("s1", DateTimeOffset.UnixEpoch, "p", "m", "h", null)]);
}

internal sealed class FakeSettings(AssSettings settings) : ISettingsProvider
{
    public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(settings);
    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => Task.CompletedTask;
    public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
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
        var hits = Items.Where(l => !l.Retired).Select(l => new LessonMatch(l, words.Count(w => (l.Title + " " + l.Rule + " " + string.Join(' ', l.Tags)).Contains(w, StringComparison.OrdinalIgnoreCase)) * 3))
            .Where(m => m.Score >= minScore).OrderByDescending(m => m.Score).Take(max).ToList();
        return Task.FromResult<IReadOnlyList<LessonMatch>>(hits);
    }
    public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) { Used.AddRange(ids); return Task.CompletedTask; }
    public Task<Result> RetireAsync(string id, CancellationToken ct) => Task.FromResult(Result.Ok());
    public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct) => Task.FromResult(Items.FirstOrDefault(l => l.Id == id) is { } l ? Result<Lesson>.Ok(l) : Result<Lesson>.Fail("lessons.not_found", id));
}

/// <summary>Only completes the container (it is validated on build); the real service is tested in Ass.Infrastructure.Environment.Tests.</summary>
internal sealed class NoPathOperations : IPathOperations
{
    public Task<Result<PathChange>> PreviewAsync(PathOperation operation, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<PathChange>> ApplyAsync(PathOperation operation, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<PathBatchChange>> PreviewBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<PathBatchChange>> ApplyBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<DirectoryListing>> ListAsync(string? path, CancellationToken ct) => throw new NotSupportedException();
}
