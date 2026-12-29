using System.ComponentModel;
using System.Text.Json.Serialization;
using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Features.Code;
using Ass.Application.Features.Diagnostics;
using Ass.Application.Features.Files;
using Ass.Application.Features.Git;
using Ass.Application.Features.Refactoring;
using Ass.Application.Features.Shell;
using Ass.Application.Features.Syntax;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Names of agent-facing tools (stable API towards the model).</summary>
public static partial class ToolNames
{
    public const string ReadFile = "read_file", WriteFile = "write_file", EditFile = "edit_file", EditFiles = "edit_files", Glob = "glob", Grep = "grep", RunShell = "run_shell";
    public const string GitStatus = "git_status", GitDiff = "git_diff", GitCommit = "git_commit", GitCreateBranch = "git_create_branch";
    public const string FindSymbols = "find_symbols", GoToDefinition = "go_to_definition", FindReferences = "find_references",
        GetOutline = "get_outline", GetTypeHierarchy = "get_type_hierarchy", GetDiagnostics = "get_diagnostics";
    public const string PreviewRename = "preview_rename", PreviewExtractMethod = "preview_extract_method", PreviewChangeSignature = "preview_change_signature",
        PreviewOrganizeUsings = "preview_organize_usings", PreviewApplyCodeFix = "preview_apply_code_fix", ApplyRefactoring = "apply_refactoring";
    public const string PreviewExtractInterface = "preview_extract_interface", PreviewMoveTypesToFiles = "preview_move_types_to_files",
        PreviewRenameFileToType = "preview_rename_file_to_type", PreviewGenerateTestSkeleton = "preview_generate_test_skeleton",
        PreviewMoveFiles = "preview_move_files";
    public const string PreviewEditMembers = "preview_edit_members", ApplySyntaxEdit = "apply_syntax_edit";
    public const string BuildProject = "build_project", RunTests = "run_tests";

    private static IReadOnlyList<string>? _all;
    private static IReadOnlySet<string>? _approval;

    private static readonly string[] CoreNames =
    [
        ReadFile, WriteFile, EditFile, EditFiles, Glob, Grep, RunShell, GitStatus, GitDiff, GitCommit, GitCreateBranch,
        FindSymbols, GoToDefinition, FindReferences, GetOutline, GetTypeHierarchy, GetDiagnostics,
        PreviewRename, PreviewExtractMethod, PreviewChangeSignature, PreviewOrganizeUsings, PreviewApplyCodeFix, ApplyRefactoring,
        PreviewExtractInterface, PreviewMoveTypesToFiles, PreviewRenameFileToType, PreviewMoveFiles, PreviewGenerateTestSkeleton,
        PreviewEditMembers, ApplySyntaxEdit,
        BuildProject, RunTests,
    ];

    /// <summary>All tool names. Tool groups live in their own partial files (ToolNames.*.cs) to keep additions merge-friendly.</summary>
    public static IReadOnlyList<string> All => _all ??=
    [
        ..CoreNames, ..NavigationAll, ..TestingAll, ..ProjectAll, ..NuGetAll, ..GeneratorsAll, ..KnowledgeAll, ..LessonsAll, ..OpenSpecAll, ..PlanVerifyAll, ..DelegateAll, ..RepoMapAll, ..PathsAll,
        ..ReadingAll, ..SearchAll, ..BackgroundAll,
    ];

    /// <summary>Tools that always require user approval.</summary>
    public static IReadOnlySet<string> AlwaysApproval => _approval ??= new HashSet<string>(StringComparer.Ordinal)
        { WriteFile, EditFile, EditFiles, GitCommit, GitCreateBranch, ApplyRefactoring, ApplySyntaxEdit }
        .Concat(NavigationApproval).Concat(TestingApproval).Concat(ProjectApproval).Concat(NuGetApproval)
        .Concat(GeneratorsApproval).Concat(OpenSpecApproval).Concat(PlanVerifyApproval).Concat(PathsApproval).Concat(BackgroundApproval).Concat(DelegateApproval).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Thin adapters (AR-1): every tool sends one Mediator request and turns the <c>Result&lt;T&gt;</c> into bounded plain text.
/// Failures are returned as "ERROR [code]: message" text (never thrown) so the model can react to them.
/// </summary>
internal sealed partial class ToolCatalog(IMediator mediator, PreviewCache previews, SubAgent? subAgent = null, FormatPreviewStore? formatPreviews = null, EditAgents? editAgents = null)
{
    // One wording for the symbol address shared by every symbol-based tool (the schema repeats it per tool, so it is kept short).
    private const string SymPath = "File of the symbol (with line and column).";
    private const string SymLine = "1-based line.";
    private const string SymColumn = "1-based column.";
    private const string SymName = "Fully qualified name, instead of path/line/column.";

    // Parameters that recur across tools get one short wording. Whether a parameter is optional is already in the schema
    // ("required"), so no description repeats it; "workspace-relative" stands for "relative to the workspace root".
    private const string WsPath = "Workspace-relative path.";
    private const string SearchPath = "Only in this directory, file or .csproj.";
    private const string CsPath = "C# file path.";
    private const string OffsetLine = "First line to read (1-based, default 1).";
    private const string MaxLines = "Maximum number of lines.";
    private const string ScopePath = "Solution, project file or directory, workspace-relative (default: the whole workspace).";
    private const string ProjOrSln = "Project or solution, workspace-relative (default: the whole workspace).";
    private const string TestProj = "Test project or solution, workspace-relative (default: the whole workspace).";

    /// <summary>
    /// What a preview tool cannot do. Kept out of the tool descriptions (they are sent with every request) and appended to the error
    /// instead, which is the only moment the model needs it.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> Limits = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [ToolNames.PreviewExtractMethod] = "rejected when the selection contains return, yield or await, or would need more than one output value.",
        [ToolNames.PreviewChangeSignature] = "the method name must stay the same; every added parameter needs a default value.",
        [ToolNames.PreviewApplyCodeFix] = "only code fixes from analyzers that are part of the project are available; not every fix can be applied to all occurrences at once.",
        [ToolNames.PreviewExtractInterface] = "top-level, non-static, non-partial types only; events and operators are not extracted; fails if the target file or a type of that name exists or the result would not compile.",
        [ToolNames.PreviewMoveTypesToFiles] = "fails if no type would stay in the file, a type is partial, or a target file already exists; the result must compile.",
        [ToolNames.PreviewRenameFileToType] = "fails if the file declares zero or several top-level types (use preview_move_types_to_files first) or the target name already exists; files are never overwritten.",
        [ToolNames.PreviewMoveFiles] = "each file inside its own project only; one namespace per file; all parts of a partial type must move in the same call, to one namespace; a target must not exist; the result must compile and no name may change its meaning. Names in strings, XAML or Razor are not updated. move_path moves a file without touching any code.",
        [ToolNames.PreviewGenerateTestSkeleton] = "public top-level classes/structs only; needs an xunit test project that references the source project (project name contains 'Test' or uses xunit); fails when the test file already exists; existing files are never modified.",
        [ToolNames.PreviewImplementInterface] = "not for partial types, records or static abstract members; the result must compile.",
        [ToolNames.PreviewGenerateConstructor] = "not for partial types, records or types with a primary constructor; the result must compile (e.g. an existing constructor with the same signature is rejected).",
        [ToolNames.PreviewAddNullChecks] = "fails when the name is ambiguous or the member has no body; value-type, nullable and out parameters are skipped; expression-bodied members become block bodies.",
        [ToolNames.PreviewConvertToPrimaryConstructor] = "exactly one public instance constructor without attributes or doc comments whose body only has 'member = parameter;' assignments to own fields/auto-properties (optionally ': base(...)'); no partial types, records or structs; needs LangVersion 12+; parameter names must not clash with visible names; the result must compile.",
    };

    /// <summary>An error as text, followed by the limits of the tool when it has documented ones.</summary>
    internal static string ErrorWithLimits(Error error, string? tool) =>
        tool is not null && Limits.TryGetValue(tool, out var limits) ? $"{ToolOutput.Error(error)}\nLimits of {tool}: {limits}" : ToolOutput.Error(error);

    private IReadOnlyList<AITool>? _tools;
    private IReadOnlyList<AIFunction>? _functions;

    public IReadOnlyList<AITool> Tools => _tools ??= Functions.Select(Wrap).ToList();

    /// <summary>The same tools without the approval gate, for agents that work in a copy of the workspace. Never hand these to an agent in the user's workspace.</summary>
    internal IReadOnlyList<AIFunction> Functions => _functions ??= Build();

    public AITool Get(string name) => Tools.First(t => t.Name == name);

    private IReadOnlyList<AIFunction> Build()
    {
        var tools = new List<AIFunction>
        {
            Fn(ToolNames.ReadFile, "Reads a text file inside the workspace as numbered lines (the numbers are not part of the file). Long files come in pages: the result ends with the offset_line to continue from.", ReadFile),
            Fn(ToolNames.WriteFile, "Creates or overwrites a whole file inside the workspace. Requires user approval. Prefer edit_file for small changes; never write under .ass/ (except .ass/plans/ for saved plans and notes).", WriteFile),
            Fn(ToolNames.EditFile, "Replaces exact text in a file. old_text must match exactly once (including whitespace) unless replace_all is true. Requires user approval. Returns a one-line summary, not the diff (a short diff with replace_all).", EditFile),
            Fn(ToolNames.EditFiles, "edit_file for several edits, in one or more files, with one approval. Edits of the same file apply in order. All are checked first; if one does not apply nothing is written.", EditFiles),
            Fn(ToolNames.Glob, "Lists files matching a glob pattern (e.g. 'src/**/*.cs'). Respects .gitignore.", Glob),
            Fn(ToolNames.Grep, "Searches file contents with a regular expression. Returns 'path:line: text' (1-based); if there are too many matches, totals per project and a sample.", Grep),
            Fn(ToolNames.RunShell, "Runs a shell command in the workspace. Safe, allow-listed commands run immediately; others need user approval; denied commands fail. Output is capped and the command is killed on timeout.", RunShell),
            Fn(ToolNames.GitStatus, "Shows the current git branch and changed files.", GitStatus),
            Fn(ToolNames.GitDiff, "Shows the git diff of the working tree (or of staged changes with staged=true), optionally for one path.", GitDiff),
            Fn(ToolNames.GitCommit, "Commits changes with the given message (optionally only the listed paths). Requires user approval. Returns the commit id.", GitCommit),
            Fn(ToolNames.GitCreateBranch, "Creates a new git branch AND SWITCHES the working tree to it. Requires user approval.", GitCreateBranch),
            Fn(ToolNames.FindSymbols, "Finds C# declarations (types, members) by name in the whole solution, best match first. Look up several names in one call.", FindSymbols),
            Fn(ToolNames.GoToDefinition, "Finds the definition of a symbol (path+line+column or qualified_name).", GoToDefinition),
            Fn(ToolNames.FindReferences, "Finds all references of a symbol (path+line+column or qualified_name); when there are many, counts per project and a sample.", FindReferences),
            Fn(ToolNames.GetOutline, "Lists the declarations (types, members) of a C# file as an indented outline with 1-based line numbers.", GetOutline),
            Fn(ToolNames.GetTypeHierarchy, "Shows base types and derived/implementing types of a type (path+line+column or qualified_name).", GetTypeHierarchy),
            Fn(ToolNames.GetDiagnostics, "Returns compiler and analyzer diagnostics for a file, a project (.csproj) or, when path is omitted, the whole solution.", GetDiagnostics),
            Fn(ToolNames.PreviewRename, "Previews a Roslyn rename of one or more symbols across the solution. Positions and names are those of the current code. Read-only; returns a diff and a preview_id to pass to apply_refactoring.", PreviewRename),
            Fn(ToolNames.PreviewExtractMethod, "Previews extracting the statements in lines start_line..end_line (1-based, inclusive) into a new method. Read-only; apply with apply_refactoring.", PreviewExtractMethod),
            Fn(ToolNames.PreviewChangeSignature, "Previews changing a method signature (path+line+column or qualified_name) to new_signature, updating call sites. Keep the method name; every added parameter needs a default value. Read-only; apply with apply_refactoring.", PreviewChangeSignature),
            Fn(ToolNames.PreviewOrganizeUsings, "Previews sorting and removing unused using directives in one or more files. Read-only; apply with apply_refactoring.", PreviewOrganizeUsings),
            Fn(ToolNames.PreviewApplyCodeFix, "Previews the code fix for diagnostic_id (e.g. 'CA1822'): on one line, or without line for every occurrence in the file, or in the project when path is a .csproj. Read-only; apply with apply_refactoring.", PreviewApplyCodeFix),
            Fn(ToolNames.PreviewExtractInterface, "Previews extracting an interface from a class or struct (path+line+column or qualified_name) into a NEW file '<interface_name>.cs' next to it, from its public instance methods, properties and indexers (or only 'members'), and adds it to the type's base list. Usings are copied: run preview_organize_usings afterwards. Read-only; apply with apply_refactoring.", PreviewExtractInterface),
            Fn(ToolNames.PreviewMoveTypesToFiles, "Previews moving top-level types out of a C# file that declares several, each into '<type name>.cs' in the same folder (usings and namespace form are kept). Read-only; apply with apply_refactoring.", PreviewMoveTypesToFiles),
            Fn(ToolNames.PreviewRenameFileToType, "Previews renaming a C# file so its name matches the single top-level type it declares. Read-only; apply with apply_refactoring.", PreviewRenameFileToType),
            Fn(ToolNames.PreviewMoveFiles, "Previews moving C# files, or whole folders of them, to another folder of their project: namespaces follow the folders, and usings and qualified names are updated across the solution. Read-only; apply with apply_refactoring.", PreviewMoveFiles),
            Fn(ToolNames.PreviewGenerateTestSkeleton, "Previews a NEW xunit test class '<Type>Tests' in the test project that references the source project, with one failing placeholder [Fact] per public method (or only for the given method). Target: path+line+column or qualified_name. Read-only; apply with apply_refactoring.", PreviewGenerateTestSkeleton),
            Fn(ToolNames.ApplyRefactoring, "Applies one or more previewed refactorings (any preview_* tool whose result says to apply it with apply_refactoring) with one approval. Two that change the same file cannot be applied together; build after applying several. Fails with refactoring.stale if files changed since the preview.", ApplyRefactoring),
            Fn(ToolNames.PreviewEditMembers, "Previews replacing, inserting and removing members of C# types, several at once and across files, preserving the formatting of the rest. Each edit has op, path and: replace: member, source; insert: type, source (added at the end of the type); remove: member. member is 'Name' or 'Type.Name', for an overload 'Name(int, string)'. Edits apply in order. Read-only; apply with apply_syntax_edit.", PreviewEditMembers),
            Fn(ToolNames.ApplySyntaxEdit, "Applies a syntax edit previewed by preview_edit_members, by preview_id. Requires user approval.", ApplySyntaxEdit),
            Fn(ToolNames.BuildProject, "Runs 'dotnet build' (read-only, no approval) on the whole workspace or on one project/solution and returns 'Build succeeded' or the error/warning counts plus the MSBuild diagnostics (code, file(line,col), message), errors first, capped at 50.", BuildProject),
            Fn(ToolNames.RunTests, "Runs 'dotnet test' (read-only, no approval) on the whole workspace or on one test project, optionally only tests matching filters. Returns passed/failed/skipped counts and the failed tests (name, short message, file:line), capped at 30; the build diagnostics instead if the build fails.", RunTests),
        };
        tools.AddRange(NavigationTools());
        tools.AddRange(TestingTools());
        tools.AddRange(ProjectTools());
        tools.AddRange(NuGetTools());
        tools.AddRange(GeneratorTools());
        tools.AddRange(KnowledgeTools());
        tools.AddRange(LessonsTools());
        tools.AddRange(OpenSpecTools());
        tools.AddRange(PlanVerifyTools());
        tools.AddRange(DelegateTools());
        tools.AddRange(RepoMapTools());
        tools.AddRange(PathTools());
        tools.AddRange(ReadingTools());
        tools.AddRange(SearchTools());
        tools.AddRange(BackgroundTools());
        return tools;
    }

    private static AITool Wrap(AIFunction f) => ToolNames.AlwaysApproval.Contains(f.Name) || f.Name == ToolNames.RunShell
        ? new ApprovalRequiredAIFunction(f)
        : f;

    private static AIFunction Fn(string name, string description, Delegate d) =>
        AIFunctionFactory.Create(d, new AIFunctionFactoryOptions { Name = name, Description = description });

    private static string Render<T>(Result<T> r, Func<T, string> f) => r.IsFailure ? ToolOutput.Error(r.Error!) : f(r.Value);

    private static SymbolRef Sym(string? path, int? line, int? column, string? qualified_name) => new(Blank(path), line, column, Blank(qualified_name));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private async Task<string> Preview(IRequest<Result<RefactoringPreview>> request, CancellationToken ct, string? tool = null)
    {
        var r = await mediator.Send(request, ct).ConfigureAwait(false);
        if (r.IsFailure) return ErrorWithLimits(r.Error!, tool);
        previews.Store(r.Value.PreviewId, ToolOutput.PreviewDiffText(r.Value));
        return ToolOutput.Preview(r.Value);
    }

    // ---- files ----
    private async Task<string> ReadFile([Description(WsPath)] string path,
        [Description(OffsetLine)] int? offset_line = null,
        [Description(MaxLines)] int? max_lines = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ReadFileQuery(path, offset_line, max_lines), ct), f => ToolOutput.File(f, offset_line));

    private async Task<string> WriteFile([Description(WsPath)] string path,
        [Description("Complete new file content.")] string content, CancellationToken ct = default) =>
        Render(await mediator.Send(new WriteFileCommand(path, content), ct), _ => $"Wrote {content.Length} characters to {path}.");

    private async Task<string> EditFile([Description(WsPath)] string path,
        [Description("Exact text to find.")] string old_text, [Description("Replacement text.")] string new_text,
        [Description("Replace every occurrence instead of requiring exactly one.")] bool replace_all = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new EditFileCommand(path, old_text, new_text, replace_all), ct), d => ToolOutput.Edited(d, replace_all));

    private async Task<string> EditFiles([Description("At most 100 edits; old_text must match exactly once unless replace_all is true.")] EditItem[] edits, CancellationToken ct = default)
    {
        var list = EditBatch.Edits(edits);
        return Render(await mediator.Send(new EditFilesCommand(list), ct), d => ToolOutput.EditedFiles(d, list.Count, list.Any(e => e.ReplaceAll)));
    }

    private async Task<string> Glob([Description("Glob pattern, e.g. 'src/**/*.cs'.")] string pattern, CancellationToken ct = default) =>
        Render(await mediator.Send(new GlobFilesQuery(pattern), ct), m => ToolOutput.Lines(m.Select(x => x.Path), "No files matched."));

    private async Task<string> Grep([Description("Regular expression.")] string pattern,
        [Description("Glob restricting the searched files.")] string? glob = null,
        [Description("Case-insensitive match.")] bool ignore_case = false,
        [Description("Maximum number of matches (default 200).")] int max_results = 200,
        [Description("Lines shown around a match (0-10); '>' marks matches.")] int context_lines = 0,
        [Description("Only list paths with their match counts, highest first.")] bool files_only = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GrepFilesQuery(new GrepOptions(pattern, Blank(glob), ignore_case, max_results, context_lines, files_only)), ct),
            r => files_only ? ToolOutput.GrepFiles(r, max_results) : ToolOutput.Grep(r));

    // ---- shell ----
    private async Task<string> RunShell([Description("Command line to run.")] string command,
        [Description("Working directory, workspace-relative (default: the root).")] string? working_directory = null,
        [Description("Timeout in seconds (default from settings).")] int? timeout_seconds = null, CancellationToken ct = default)
    {
        var timeout = timeout_seconds is > 0 ? TimeSpan.FromSeconds(timeout_seconds.Value) : (TimeSpan?)null;
        var r = await mediator.Send(new RunShellCommand(command, Blank(working_directory), timeout), ct).ConfigureAwait(false);
        return Render(r, s => ToolOutput.BoundHeadTail(
            $"exit code: {s.ExitCode}{(s.TimedOut ? " (timed out and killed)" : "")}{(s.OutputTruncated ? " (results truncated: the middle of the output was dropped at the byte limit)" : "")}{(s.OutputFile is null ? "" : $"\nwhole output: {s.OutputFile}")}\n{ToolOutput.CollapseRepeats(s.Output)}",
            hint: s.OutputFile is null ? "re-run with a narrower command (e.g. pipe through grep/head/tail)" : $"grep or read_file {s.OutputFile} instead of running the command again"));
    }

    // ---- git ----
    private async Task<string> GitStatus(CancellationToken ct = default) =>
        Render(await mediator.Send(new GetGitStatusQuery(), ct), s =>
            $"Branch: {s.Branch ?? "(detached)"}\n" + ToolOutput.Lines(s.Entries.Select(e => $"{e.Status} {e.Path}"), "Working tree clean."));

    private async Task<string> GitDiff([Description("Limit the diff to this path.")] string? path = null,
        [Description("Show staged changes instead of working-tree changes.")] bool staged = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetGitDiffQuery(Blank(path), staged), ct), d => string.IsNullOrWhiteSpace(d) ? "No changes." : ToolOutput.Bound(d));

    private async Task<string> GitCommit([Description("Commit message.")] string message,
        [Description("Only commit these paths (default: all changes).")] string[]? paths = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GitCommitCommand(message, paths), ct), id => $"Committed: {id}");

    private async Task<string> GitCreateBranch([Description("New branch name.")] string name, CancellationToken ct = default) =>
        Render(await mediator.Send(new GitCreateBranchCommand(name), ct), _ => $"Created branch '{name}' and switched to it.");

    // ---- code intelligence ----
    private async Task<string> FindSymbols([Description("Name or part of it, or several separated by commas (max 10).")] string query,
        [Description("type, class, interface, struct, enum, delegate, method, property, field or event.")] string? kind = null,
        [Description(SearchPath)] string? path = null,
        [Description("Also return the source of the best matches.")] bool include_code = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new FindSymbolsQuery(query, Blank(kind), Blank(path), include_code), ct),
            m => ToolOutput.SymbolSearch(m, new SymbolSearch([], Blank(kind), Blank(path), include_code)));

    private async Task<string> GoToDefinition([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GoToDefinitionQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.Symbol);

    private async Task<string> FindReferences([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null,
        [Description(SearchPath)] string? within = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new FindReferencesQuery(Sym(path, line, column, qualified_name), Blank(within)), ct), r => ToolOutput.References(r, Blank(within)));

    private async Task<string> GetOutline([Description(CsPath)] string path, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetOutlineQuery(path), ct), ToolOutput.Outline);

    private async Task<string> GetTypeHierarchy([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetTypeHierarchyQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.Symbols);

    private async Task<string> GetDiagnostics([Description("File, .csproj, or omit for the whole solution.")] string? path = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetDiagnosticsQuery(Blank(path)), ct), ToolOutput.Diagnostics);

    // ---- refactorings ----
    private Task<string> PreviewRename([Description("At most 50. Symbol: path+line+column or qualified_name.")] RenameItem[] renames, CancellationToken ct = default) =>
        Preview(new PreviewRenameQuery((renames ?? []).Select(r => r is null ? null! : new SymbolRename(Sym(r.Path, r.Line, r.Column, r.QualifiedName), r.NewName)).ToList()), ct, ToolNames.PreviewRename);

    private Task<string> PreviewExtractMethod([Description(CsPath)] string path, [Description("First line of the selection (1-based).")] int start_line,
        [Description("Last line of the selection (1-based, inclusive).")] int end_line, [Description("Name of the new method.")] string method_name, CancellationToken ct = default) =>
        Preview(new PreviewExtractMethodQuery(path, start_line, end_line, method_name), ct, ToolNames.PreviewExtractMethod);

    private Task<string> PreviewChangeSignature([Description(SymPath)] string? path, [Description(SymLine)] int? line,
        [Description(SymColumn)] int? column, [Description("Full new method signature, e.g. 'int Add(int a, int b, int c = 0)'.")] string new_signature,
        [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewChangeSignatureQuery(Sym(path, line, column, qualified_name), new_signature), ct, ToolNames.PreviewChangeSignature);

    private Task<string> PreviewOrganizeUsings([Description("C# file paths.")] string[] paths, CancellationToken ct = default) =>
        Preview(new PreviewOrganizeUsingsQuery(paths ?? []), ct, ToolNames.PreviewOrganizeUsings);

    private Task<string> PreviewApplyCodeFix([Description("C# file, or .csproj.")] string path, [Description("Diagnostic id, e.g. CS0219.")] string diagnostic_id,
        [Description("1-based line of the diagnostic; omit to fix all.")] int? line = null, CancellationToken ct = default) =>
        Preview(new PreviewApplyCodeFixQuery(path, diagnostic_id, line), ct, ToolNames.PreviewApplyCodeFix);

    private Task<string> PreviewExtractInterface([Description(SymPath)] string? path, [Description(SymLine)] int? line,
        [Description(SymColumn)] int? column, [Description("Name of the new interface, e.g. 'IOrderService'.")] string interface_name,
        [Description("Only extract these members (by name; indexer is 'this'). Default: all public instance members.")] string[]? members = null,
        [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewExtractInterfaceQuery(Sym(path, line, column, qualified_name), interface_name, members), ct, ToolNames.PreviewExtractInterface);

    private Task<string> PreviewMoveTypesToFiles([Description(CsPath)] string path, [Description("Names of the top-level types to move; at least one type must stay.")] string[] type_names, CancellationToken ct = default) =>
        Preview(new PreviewMoveTypesToFilesQuery(path, type_names ?? []), ct, ToolNames.PreviewMoveTypesToFiles);

    private Task<string> PreviewRenameFileToType([Description(CsPath)] string path, CancellationToken ct = default) =>
        Preview(new PreviewRenameFileToTypeQuery(path), ct, ToolNames.PreviewRenameFileToType);

    private Task<string> PreviewMoveFiles([Description("At most 100. path: C# file or folder; destination: its complete new path; new_namespace: for a file, instead of the one the folders give.")] FileMoveItem[] moves, CancellationToken ct = default) =>
        Preview(new PreviewMoveFilesQuery((moves ?? []).Select(m => m is null ? null! : new FileMove(m.Path, m.Destination, Blank(m.NewNamespace))).ToList()), ct, ToolNames.PreviewMoveFiles);

    private Task<string> PreviewGenerateTestSkeleton([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewGenerateTestSkeletonQuery(Sym(path, line, column, qualified_name)), ct, ToolNames.PreviewGenerateTestSkeleton);

    private async Task<string> ApplyRefactoring([Description("Ids returned by preview_* refactoring tools.")] string[] preview_ids, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplyRefactoringCommand(preview_ids ?? []), ct), ToolOutput.Applied);

    private Task<string> PreviewEditMembers([Description("At most 100: [{\"op\":\"replace\",\"path\":\"src/A.cs\",\"member\":\"A.Run\",\"source\":\"public void Run() { }\"}].")] MemberEdit[] edits, CancellationToken ct = default) =>
        Preview(new PreviewEditMembersQuery(edits ?? []), ct, ToolNames.PreviewEditMembers);

    private async Task<string> ApplySyntaxEdit([Description("Id returned by preview_edit_members.")] string preview_id, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplySyntaxEditCommand(preview_id), ct), ToolOutput.Applied);

    // ---- build and test ----
    private async Task<string> BuildProject([Description(ScopePath)] string? project = null,
        [Description("Build configuration, e.g. Debug or Release.")] string? configuration = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new BuildProjectQuery(Blank(project), Blank(configuration)), ct), BuildToolOutput.Build);

    private async Task<string> RunTests([Description(TestProj)] string? project = null,
        [Description("VSTest filters, e.g. 'FullyQualifiedName~MyClass' or 'Name=MyTest'; a test matching any of them runs. No '&', '|', quotes or shell metacharacters.")] string[]? filters = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new RunTestsQuery(Blank(project), filters), ct), BuildToolOutput.Tests);
}

/// <summary>One entry of preview_move_files.</summary>
internal sealed record FileMoveItem(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("destination")] string Destination,
    [property: JsonPropertyName("new_namespace")] string? NewNamespace = null);

/// <summary>One entry of preview_rename.</summary>
internal sealed record RenameItem(
    [property: JsonPropertyName("new_name")] string NewName,
    [property: JsonPropertyName("path")] string? Path = null,
    [property: JsonPropertyName("line")] int? Line = null,
    [property: JsonPropertyName("column")] int? Column = null,
    [property: JsonPropertyName("qualified_name")] string? QualifiedName = null);
