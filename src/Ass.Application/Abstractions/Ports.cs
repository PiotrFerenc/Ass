using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>Root of the user's solution. All file access is confined under it (SEC-1).</summary>
public interface IWorkspaceRoot
{
    string RootPath { get; }
    /// <summary>Resolves a relative/absolute path, canonicalising symlinks and '..'. Fails with "path.outside_root".</summary>
    Result<string> Resolve(string path);
    string ToRelative(string absolutePath);
}

public interface IFileSystem
{
    Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct);
    /// <summary>Cheap existence probe: resolves the path and asks the file system, without reading the file. Fails only when the path cannot be resolved (e.g. "path.outside_root").</summary>
    Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct);
    /// <summary>Computes diff for creating/overwriting a file without writing (for approval prompts).</summary>
    Task<Result<FileDiff>> PreviewWriteAsync(string path, string newText, CancellationToken ct);
    Task<Result> WriteAsync(string path, string text, CancellationToken ct);
    /// <summary>Exact single-occurrence replacement unless replaceAll.</summary>
    Task<Result<FileDiff>> PreviewEditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct);
    Task<Result<FileDiff>> EditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct);
    Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct);   // respects .gitignore
    Task<Result<IReadOnlyList<GrepMatch>>> GrepAsync(GrepOptions options, CancellationToken ct);
}

/// <summary>
/// Read-only access to the knowledge-base directory configured in Ass:KnowledgeBasePath. Independent of the workspace:
/// paths are confined under the knowledge-base root (symlinks and '..' resolved), nothing is ever written.
/// </summary>
public interface IKnowledgeBase
{
    /// <summary>Keyword search (case- and diacritics-insensitive, any term matches, files with more distinct terms rank first).</summary>
    Task<Result<KnowledgeSearchResult>> SearchAsync(string query, string? glob, int maxResults, CancellationToken ct);
    Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct);
    /// <summary>Lists files under <paramref name="path"/> (knowledge-base relative; null = root), capped.</summary>
    Task<Result<IReadOnlyList<KnowledgeEntry>>> ListAsync(string? path, CancellationToken ct);
}

/// <summary>
/// OpenSpec spec-driven workflow in the workspace: current specs in openspec/specs/&lt;capability&gt;/spec.md, active changes in
/// openspec/changes/&lt;id&gt;/ (proposal.md, tasks.md, design.md, specs/&lt;capability&gt;/spec.md with ADDED/MODIFIED/REMOVED/RENAMED deltas).
/// Authoring happens with the ordinary file tools; this port does the deterministic parts.
/// </summary>
public interface IOpenSpec
{
    Task<Result<OpenSpecOverview>> ListAsync(CancellationToken ct);
    /// <summary>Validates one change (null = all active changes), including a dry-run of merging its deltas into the current specs.</summary>
    Task<Result<IReadOnlyList<OpenSpecValidation>>> ValidateAsync(string? changeId, CancellationToken ct);
    /// <summary>Validates, merges the deltas into the specs and moves the change to openspec/changes/archive/yyyy-MM-dd-&lt;id&gt;.</summary>
    Task<Result<OpenSpecArchiveResult>> ArchiveAsync(string changeId, bool allowOpenTasks, CancellationToken ct);
}

public interface ICommandPolicy { CommandEvaluation Evaluate(string command); }

/// <summary>Optional capability of a command policy: true when the command is allowed by the built-in read-only list alone (ignoring user-added allow patterns).</summary>
public interface IBuiltInCommandCheck { bool IsAllowedByBuiltInList(string command); }

public interface IShellRunner { Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct); }

public interface IGitService
{
    Task<bool> IsRepositoryAsync(CancellationToken ct);
    Task<Result<GitInitResult>> InitAsync(CancellationToken ct);                 // git init + baseline commit
    Task<Result<GitStatus>> StatusAsync(CancellationToken ct);
    Task<Result<string>> DiffAsync(string? path, bool staged, CancellationToken ct);
    /// <summary>One diff for several paths (a single git process). An empty list gives an empty diff. Hunks come in git's order, not in the order of <paramref name="paths"/>.</summary>
    Task<Result<string>> DiffPathsAsync(IReadOnlyList<string> paths, bool staged, CancellationToken ct);
    /// <summary>
    /// The tracked changes a commit of everything would record: staged and unstaged together, compared with the last commit (untracked
    /// files are not part of it). Implementations should answer with one git process; the default asks for the two diffs one after the
    /// other and joins them, which is also what a repository without a commit gets.
    /// </summary>
    async Task<Result<string>> DiffAllAsync(CancellationToken ct)
    {
        var unstaged = await DiffAsync(null, false, ct);
        if (unstaged.IsFailure) return unstaged;
        var staged = await DiffAsync(null, true, ct);
        if (staged.IsFailure) return staged;
        if (staged.Value.Length == 0) return unstaged;
        return unstaged.Value.Length == 0 ? staged : unstaged.Value + "\n" + staged.Value;
    }
    Task<Result<string>> CommitAsync(string message, IReadOnlyList<string>? paths, CancellationToken ct);
    Task<Result> CreateBranchAsync(string name, CancellationToken ct);

    /// <summary>All worktrees of the repository; the ones lying directly in the directory Ass manages are marked.</summary>
    Task<Result<GitWorktreeList>> ListWorktreesAsync(CancellationToken ct);
    /// <summary>
    /// Creates a worktree named <paramref name="name"/> in the directory Ass manages (always outside the workspace; the caller never
    /// chooses the location). Checks out the existing local <paramref name="branch"/>, or creates a branch called <paramref name="name"/>
    /// at <paramref name="baseRef"/> (default HEAD). Nothing in the current working tree changes.
    /// </summary>
    Task<Result<GitWorktreeAdded>> AddWorktreeAsync(string name, string? branch, string? baseRef, CancellationToken ct);
    /// <summary>
    /// Removes a worktree Ass manages; its branch stays. Fails when it has uncommitted or untracked changes, unless
    /// <paramref name="discardChanges"/> is true: then they are deleted for good.
    /// </summary>
    Task<Result<GitWorktreeRemoved>> RemoveWorktreeAsync(string name, bool discardChanges, CancellationToken ct);
}

public interface ICheckpointService
{
    Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct);   // hidden ref, does not touch the user's branch
    Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct);
    Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct);       // used by /undo

    /// <summary>
    /// What changed from the commit <paramref name="baseRef"/> ("HEAD", a branch, a commit id) to the working tree as it is now, as a
    /// unified diff without context lines: staged and unstaged changes of tracked files, untracked files as new files, ignored files
    /// left out, renames detected, paths relative to the workspace. <paramref name="pathPattern"/> ("*" and a file-name ending, such as "*.cs")
    /// limits the files. Nothing in the repository the user sees changes. The default says the operation is not available.
    /// </summary>
    Task<Result<string>> DiffWorkingTreeAsync(string baseRef, string? pathPattern, CancellationToken ct) =>
        Task.FromResult(Result<string>.Fail("checkpoint.diff_unsupported", "This checkpoint service cannot diff the working tree."));

    /// <summary>Like <see cref="DiffWorkingTreeAsync"/>, from the state a checkpoint recorded (untracked files of that moment included).</summary>
    Task<Result<string>> DiffSinceCheckpointAsync(string checkpointId, string? pathPattern, CancellationToken ct) =>
        Task.FromResult(Result<string>.Fail("checkpoint.diff_unsupported", "This checkpoint service cannot diff the working tree."));
}

public interface ICodeNavigation
{
    Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct);
    Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef symbol, CancellationToken ct);
    Task<Result<IReadOnlyList<ReferenceInfo>>> FindReferencesAsync(SymbolRef symbol, CancellationToken ct);
    Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string path, CancellationToken ct);
    Task<Result<IReadOnlyList<SymbolInfo>>> GetTypeHierarchyAsync(SymbolRef type, CancellationToken ct);
    Task<Result<IReadOnlyList<SymbolInfo>>> FindImplementationsAsync(SymbolRef symbol, CancellationToken ct);
    Task<Result<CallHierarchy>> GetCallHierarchyAsync(SymbolRef method, int depth, bool includeCallees, CancellationToken ct);
    Task<Result<SymbolDetails>> GetSymbolDetailsAsync(SymbolRef symbol, CancellationToken ct);
    Task<Result<TypeMembers>> GetTypeMembersAsync(string qualifiedTypeName, bool includeInherited, bool includeNonPublic, CancellationToken ct);
}

public interface IDiagnosticsService
{
    /// <summary>Path = file, project (.csproj) or null for the entire solution.</summary>
    Task<Result<IReadOnlyList<DiagnosticInfo>>> GetDiagnosticsAsync(string? path, CancellationToken ct);
}

/// <summary>Two-step refactorings (FR-R5): Preview* computes and stores changes (in-memory, bounded, kept across turns until they expire), Apply writes them.</summary>
public interface IRefactoringService
{
    Task<Result<RefactoringPreview>> PreviewRenameAsync(SymbolRef symbol, string newName, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewExtractMethodAsync(string path, int startLine, int endLine, string methodName, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewChangeSignatureAsync(SymbolRef method, string newSignature, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewOrganizeUsingsAsync(string path, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewApplyCodeFixAsync(string path, string diagnosticId, int line, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewExtractInterfaceAsync(SymbolRef type, string interfaceName, IReadOnlyList<string>? members, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewMoveTypeToFileAsync(string path, string typeName, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewRenameFileToTypeAsync(string path, CancellationToken ct);
    /// <summary>Moves a C# file inside its project; the namespace follows the folders (or is <paramref name="newNamespace"/>) and all references are updated.</summary>
    Task<Result<RefactoringPreview>> PreviewMoveFileAsync(string path, string destination, string? newNamespace, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewGenerateTestSkeletonAsync(SymbolRef target, CancellationToken ct);
    /// <summary>Rejects with "refactoring.stale" when files changed after the preview.</summary>
    Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct);
}

/// <summary>Syntax-tree based edits (FR-R4) that preserve formatting. Same preview/apply contract.</summary>
public interface ISyntaxEditor
{
    Task<Result<RefactoringPreview>> PreviewReplaceMemberAsync(string path, string memberName, string newMemberSource, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewInsertMemberAsync(string path, string typeName, string memberSource, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewRemoveMemberAsync(string path, string typeName, string memberName, CancellationToken ct);
    Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct);
}

public interface ISettingsProvider
{
    Task<AssSettings> LoadAsync(CancellationToken ct);
    /// <summary>Remembers (in appsettings.json beside the program) that the user declined `git init` for this root; OfferGitInit is then false for it.</summary>
    Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct);
    /// <summary>Writes a key of the "Ass" section to appsettings.json (atomically, preserving other keys). Refuses ApiKey/Headers. If the file is read-only the change is kept in memory for this process.</summary>
    Task SaveSettingAsync(string key, object? value, CancellationToken ct);
}

public interface ISessionStore
{
    Task SaveAsync(SessionMeta meta, string serializedSession, CancellationToken ct);
    Task<(SessionMeta Meta, string Serialized)?> LoadAsync(string id, CancellationToken ct);
    Task<IReadOnlyList<SessionMeta>> ListAsync(CancellationToken ct);
}

/// <summary>Conversation summaries written by context compaction, stored beside the session as "&lt;id&gt;.summary.md".</summary>
public interface ISessionSummaryStore
{
    /// <summary>Writes the summary atomically; returns the workspace-relative path it was written to.</summary>
    Task<string> SaveSummaryAsync(string sessionId, string summary, CancellationToken ct);
    Task<string?> LoadSummaryAsync(string sessionId, CancellationToken ct);
}

/// <summary>Project memory file (CLAUDE.md-style) and trust store for skill sets.</summary>
public interface IProjectMemory { Task<string?> LoadAsync(CancellationToken ct); }
public interface ISkillTrustStore
{
    /// <summary>Key is "<dir>#<contentHash>"; changed content => untrusted.</summary>
    Task<bool> IsTrustedAsync(string key, CancellationToken ct);
    Task TrustAsync(string key, CancellationToken ct);
}
