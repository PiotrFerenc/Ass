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
    /// <summary>Makes every check of <see cref="EditManyAsync"/> and returns one diff per file, without writing.</summary>
    Task<Result<IReadOnlyList<FileDiff>>> PreviewEditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct);
    /// <summary>
    /// Several edits in one or more files. Edits of the same file apply in order, each to the result of the one before. Nothing is written when
    /// one of them does not apply. When a write fails half-way the call stops there, and the error says which files were written.
    /// </summary>
    Task<Result<IReadOnlyList<FileDiff>>> EditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct);
    Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct);   // respects .gitignore
    Task<Result<GrepResult>> GrepAsync(GrepOptions options, CancellationToken ct);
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

/// <summary>Commands that keep running between calls; all of them end with the application.</summary>
public interface IBackgroundShell
{
    Result<BackgroundProcess> Start(string command, string? workingDirectory);
    IReadOnlyList<BackgroundProcess> List();
    /// <summary>Output since the last read; waits at most <paramref name="wait"/> for new output, for <paramref name="until"/> in it, or for the end of the process.</summary>
    Task<Result<BackgroundOutput>> ReadAsync(string id, TimeSpan wait, string? until, CancellationToken ct);
    Task<Result<BackgroundOutput>> StopAsync(string id, CancellationToken ct);
}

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
}

public interface ICheckpointService
{
    Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct);   // hidden ref, does not touch the user's branch
    Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct);
    Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct);       // used by /undo
}

public interface ICodeNavigation
{
    /// <summary>Declarations matching one name, best first, as a plain capped list.</summary>
    Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct);
    /// <summary>Like <see cref="FindSymbolsAsync"/> for several names, with filters, totals and optionally source. One entry per name, in the order given.</summary>
    Task<Result<IReadOnlyList<SymbolMatches>>> SearchSymbolsAsync(SymbolSearch search, CancellationToken ct);
    Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef symbol, CancellationToken ct);
    /// <summary><paramref name="within"/>: only references in this workspace-relative directory, file or .csproj (null = everywhere).</summary>
    Task<Result<ReferenceList>> FindReferencesAsync(SymbolRef symbol, string? within, CancellationToken ct);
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
    /// <summary>One preview for all renames; the symbols are those of the current code, also when a rename before changes their name or position.</summary>
    Task<Result<RefactoringPreview>> PreviewRenameAsync(IReadOnlyList<SymbolRename> renames, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewExtractMethodAsync(string path, int startLine, int endLine, string methodName, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewChangeSignatureAsync(SymbolRef method, string newSignature, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewOrganizeUsingsAsync(IReadOnlyList<string> paths, CancellationToken ct);
    /// <summary>
    /// The fix for the diagnostic on one line, or, without a line, for every occurrence in the file (or in the project when the path is a
    /// .csproj). The latter needs a fix that supports being applied everywhere ("refactoring.no_fix_all" otherwise).
    /// </summary>
    Task<Result<RefactoringPreview>> PreviewApplyCodeFixAsync(string path, string diagnosticId, int? line, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewExtractInterfaceAsync(SymbolRef type, string interfaceName, IReadOnlyList<string>? members, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewMoveTypesToFilesAsync(string path, IReadOnlyList<string> typeNames, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewRenameFileToTypeAsync(string path, CancellationToken ct);
    /// <summary>Moves C# files inside their project with one preview; their namespaces follow the folders and all references are updated. Nothing is previewed when one is refused.</summary>
    Task<Result<RefactoringPreview>> PreviewMoveFilesAsync(IReadOnlyList<FileMove> moves, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewGenerateTestSkeletonAsync(SymbolRef target, CancellationToken ct);
    /// <summary>Applies the previews together, or none: "refactoring.stale" when files changed after a preview, "refactoring.conflict" when two touch the same file.</summary>
    Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> previewIds, CancellationToken ct);
}

public sealed record SymbolRename(SymbolRef Symbol, string NewName);

/// <summary>One C# file, or a folder with all C# files below it, and its complete new path.</summary>
/// <param name="NewNamespace">Used instead of the namespace the folders give; for a single file only.</param>
public sealed record FileMove(string Path, string Destination, string? NewNamespace = null);

/// <summary>One edit of a type member.</summary>
/// <param name="Op">replace (needs member and source), insert (type and source; added at the end of the type) or remove (member).</param>
/// <param name="Type">Type name, qualified by its outer types when needed ("Outer.Inner"); optional for replace and remove.</param>
/// <param name="Member">"Name" or "Type.Name"; one overload is picked by its parameter types: "Name(int, string)".</param>
public sealed record MemberEdit(string Op, string Path, string? Type = null, string? Member = null, string? Source = null)
{
    public const string Replace = "replace", Insert = "insert", Remove = "remove";
}

/// <summary>Syntax-tree based edits (FR-R4) that preserve formatting. Same preview/apply contract.</summary>
public interface ISyntaxEditor
{
    /// <summary>One preview for all edits. They apply in order, each to the result of the one before; nothing is previewed when one does not apply.</summary>
    Task<Result<RefactoringPreview>> PreviewEditMembersAsync(IReadOnlyList<MemberEdit> edits, CancellationToken ct);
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
