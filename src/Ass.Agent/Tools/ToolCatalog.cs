using System.ComponentModel;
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
    public const string ReadFile = "read_file", WriteFile = "write_file", EditFile = "edit_file", Glob = "glob", Grep = "grep", RunShell = "run_shell";
    public const string GitStatus = "git_status", GitDiff = "git_diff", GitCommit = "git_commit", GitCreateBranch = "git_create_branch";
    public const string FindSymbols = "find_symbols", GoToDefinition = "go_to_definition", FindReferences = "find_references",
        GetOutline = "get_outline", GetTypeHierarchy = "get_type_hierarchy", GetDiagnostics = "get_diagnostics";
    public const string PreviewRename = "preview_rename", PreviewExtractMethod = "preview_extract_method", PreviewChangeSignature = "preview_change_signature",
        PreviewOrganizeUsings = "preview_organize_usings", PreviewApplyCodeFix = "preview_apply_code_fix", ApplyRefactoring = "apply_refactoring";
    public const string PreviewExtractInterface = "preview_extract_interface", PreviewMoveTypeToFile = "preview_move_type_to_file",
        PreviewRenameFileToType = "preview_rename_file_to_type", PreviewGenerateTestSkeleton = "preview_generate_test_skeleton";
    public const string PreviewReplaceMember = "preview_replace_member", PreviewInsertMember = "preview_insert_member",
        PreviewRemoveMember = "preview_remove_member", ApplySyntaxEdit = "apply_syntax_edit";
    public const string BuildProject = "build_project", RunTests = "run_tests";

    private static IReadOnlyList<string>? _all;
    private static IReadOnlySet<string>? _approval;

    private static readonly string[] CoreNames =
    [
        ReadFile, WriteFile, EditFile, Glob, Grep, RunShell, GitStatus, GitDiff, GitCommit, GitCreateBranch,
        FindSymbols, GoToDefinition, FindReferences, GetOutline, GetTypeHierarchy, GetDiagnostics,
        PreviewRename, PreviewExtractMethod, PreviewChangeSignature, PreviewOrganizeUsings, PreviewApplyCodeFix, ApplyRefactoring,
        PreviewExtractInterface, PreviewMoveTypeToFile, PreviewRenameFileToType, PreviewGenerateTestSkeleton,
        PreviewReplaceMember, PreviewInsertMember, PreviewRemoveMember, ApplySyntaxEdit,
        BuildProject, RunTests,
    ];

    /// <summary>All tool names. Tool groups live in their own partial files (ToolNames.*.cs) to keep additions merge-friendly.</summary>
    public static IReadOnlyList<string> All => _all ??=
    [
        ..CoreNames, ..NavigationAll, ..TestingAll, ..ProjectAll, ..NuGetAll, ..GeneratorsAll, ..EfAll, ..KnowledgeAll, ..LessonsAll, ..OpenSpecAll, ..PlanVerifyAll, ..ExploreAll, ..RepoMapAll,
    ];

    /// <summary>Tools that always require user approval.</summary>
    public static IReadOnlySet<string> AlwaysApproval => _approval ??= new HashSet<string>(StringComparer.Ordinal)
        { WriteFile, EditFile, GitCommit, GitCreateBranch, ApplyRefactoring, ApplySyntaxEdit }
        .Concat(NavigationApproval).Concat(TestingApproval).Concat(ProjectApproval).Concat(NuGetApproval)
        .Concat(GeneratorsApproval).Concat(EfApproval).Concat(OpenSpecApproval).Concat(PlanVerifyApproval).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Thin adapters (AR-1): every tool sends one Mediator request and turns the <c>Result&lt;T&gt;</c> into bounded plain text.
/// Failures are returned as "ERROR [code]: message" text (never thrown) so the model can react to them.
/// </summary>
internal sealed partial class ToolCatalog(IMediator mediator, PreviewCache previews, ExploreSubAgent? explore = null)
{
    private const string Pos = "Line and column numbers are 1-based.";

    private IReadOnlyList<AITool>? _tools;

    public IReadOnlyList<AITool> Tools => _tools ??= Build();

    public AITool Get(string name) => Tools.First(t => t.Name == name);

    private IReadOnlyList<AITool> Build()
    {
        var tools = new List<AIFunction>
        {
            Fn(ToolNames.ReadFile, "Reads a text file inside the workspace. Returns numbered lines (the numbers are not part of the file). Large files are truncated: use offset_line (1-based) and max_lines to page.", ReadFile),
            Fn(ToolNames.WriteFile, "Creates or overwrites a whole file inside the workspace. Requires user approval. Prefer edit_file for small changes; never write under .ass/ (except .ass/plans/ for saved plans and notes).", WriteFile),
            Fn(ToolNames.EditFile, "Replaces exact text in a file. old_text must match exactly once (including whitespace) unless replace_all is true. Requires user approval. Returns the applied diff.", EditFile),
            Fn(ToolNames.Glob, "Lists files matching a glob pattern (e.g. 'src/**/*.cs'). Respects .gitignore. Output is capped.", Glob),
            Fn(ToolNames.Grep, "Searches file contents with a regular expression. Optional glob filter limits the files searched. Returns 'path:line: text' (line is 1-based). Output is capped.", Grep),
            Fn(ToolNames.RunShell, "Runs a shell command in the workspace. Safe, allow-listed commands run immediately; others need user approval; denied commands fail. Output is capped and the command is killed on timeout.", RunShell),
            Fn(ToolNames.GitStatus, "Shows the current git branch and changed files.", GitStatus),
            Fn(ToolNames.GitDiff, "Shows the git diff of the working tree (or of staged changes with staged=true), optionally for one path. Output is capped.", GitDiff),
            Fn(ToolNames.GitCommit, "Commits changes with the given message (optionally only the listed paths). Requires user approval. Returns the commit id.", GitCommit),
            Fn(ToolNames.GitCreateBranch, "Creates a new git branch AND SWITCHES the working tree to it. Requires user approval.", GitCreateBranch),
            Fn(ToolNames.FindSymbols, "Finds C# symbols (types, members) by name using Roslyn. Results are capped; a note is added when truncated. " + Pos, FindSymbols),
            Fn(ToolNames.GoToDefinition, "Finds the definition of a symbol given either path+line+column or a fully qualified name. " + Pos, GoToDefinition),
            Fn(ToolNames.FindReferences, "Finds all references of a symbol given either path+line+column or a fully qualified name. Results are capped. " + Pos, FindReferences),
            Fn(ToolNames.GetOutline, "Lists the declarations (types, members) of a C# file as an indented outline with 1-based line numbers.", GetOutline),
            Fn(ToolNames.GetTypeHierarchy, "Shows base types and derived/implementing types of a type given path+line+column or a qualified name. " + Pos, GetTypeHierarchy),
            Fn(ToolNames.GetDiagnostics, "Returns compiler and analyzer diagnostics for a file, a project (.csproj) or, when path is omitted, the whole solution. Results are capped.", GetDiagnostics),
            Fn(ToolNames.PreviewRename, "Previews a Roslyn rename of a symbol across the solution. Read-only; returns a diff and a preview_id to pass to apply_refactoring. " + Pos, PreviewRename),
            Fn(ToolNames.PreviewExtractMethod, "Previews extracting the statements in lines start_line..end_line (1-based, inclusive) into a new method. Limits: rejected when the selection contains return, yield or await, or would need more than one output value. Read-only; apply with apply_refactoring.", PreviewExtractMethod),
            Fn(ToolNames.PreviewChangeSignature, "Previews changing a method signature (given as path+line+column or qualified name) to new_signature, updating call sites. Limits: the method name must stay the same; every added parameter needs a default value. Read-only; apply with apply_refactoring. " + Pos, PreviewChangeSignature),
            Fn(ToolNames.PreviewOrganizeUsings, "Previews sorting and removing unused using directives in a file. Read-only; apply with apply_refactoring.", PreviewOrganizeUsings),
            Fn(ToolNames.PreviewApplyCodeFix, "Previews the code fix for diagnostic_id (e.g. 'CS8019') reported on the given 1-based line. Limit: only code fixes from analyzers that are part of the project are available. Read-only; apply with apply_refactoring.", PreviewApplyCodeFix),
            Fn(ToolNames.PreviewExtractInterface, "Previews extracting an interface from a class or struct (path+line+column or qualified name) into a NEW file '<interface_name>.cs' next to the class, containing its public instance methods, properties and indexers (optionally only those named in members), and adds the interface to the type's base list. Limits: top-level, non-static, non-partial types only; events and operators are not extracted; usings of the original file are copied (run preview_organize_usings afterwards); fails if the target file or a type of that name exists or the result would not compile. Read-only; apply with apply_refactoring. " + Pos, PreviewExtractInterface),
            Fn(ToolNames.PreviewMoveTypeToFile, "Previews moving the top-level type type_name out of a C# file that declares several types into '<type_name>.cs' in the same folder, keeping the file's usings and its namespace form (file-scoped or block). Limits: fails if the file declares only one type, the type is partial, or the target file already exists; the result must compile. Read-only; apply with apply_refactoring.", PreviewMoveTypeToFile),
            Fn(ToolNames.PreviewRenameFileToType, "Previews renaming a C# file so its name matches the single top-level type it declares (the diff shows a rename header). Limits: fails if the file declares zero or several top-level types (use preview_move_type_to_file first) or the target name already exists; files are never overwritten. Read-only; apply with apply_refactoring.", PreviewRenameFileToType),
            Fn(ToolNames.PreviewGenerateTestSkeleton, "Previews a NEW xunit test class '<Type>Tests' in the test project that references the source project (project name contains 'Test' or uses xunit), with one [Fact] '<Method>_Scenario' per public method (or only for the given method) containing Arrange/Act/Assert comments and Assert.Fail(\"TODO\"). Limits: public top-level classes/structs only; fails when no such xunit test project exists or the test file already exists; existing files are never modified. Read-only; apply with apply_refactoring. " + Pos, PreviewGenerateTestSkeleton),
            Fn(ToolNames.ApplyRefactoring, "Applies a refactoring previewed by a preview_rename/extract_method/change_signature/organize_usings/apply_code_fix/extract_interface/move_type_to_file/rename_file_to_type/generate_test_skeleton call, by preview_id. Requires user approval; fails with refactoring.stale if files changed since the preview.", ApplyRefactoring),
            Fn(ToolNames.PreviewReplaceMember, "Previews replacing a member (method, property, field) of a C# file by new C# source, preserving formatting of the rest. Read-only; apply with apply_syntax_edit.", PreviewReplaceMember),
            Fn(ToolNames.PreviewInsertMember, "Previews inserting a member into the type type_name of a C# file. Read-only; apply with apply_syntax_edit.", PreviewInsertMember),
            Fn(ToolNames.PreviewRemoveMember, "Previews removing a member from the type type_name of a C# file. Read-only; apply with apply_syntax_edit.", PreviewRemoveMember),
            Fn(ToolNames.ApplySyntaxEdit, "Applies a syntax edit previewed by preview_replace_member/insert_member/remove_member, by preview_id. Requires user approval.", ApplySyntaxEdit),
            Fn(ToolNames.BuildProject, "Runs 'dotnet build' (read-only, no approval) on the whole workspace or on one project/solution path inside it and returns 'Build succeeded' or the error/warning counts plus a structured list of MSBuild diagnostics (code, workspace-relative file(line,col), message), errors first, de-duplicated, capped at 50. Fix errors with edit_file, then call again.", BuildProject),
            Fn(ToolNames.RunTests, "Runs 'dotnet test' (read-only, no approval) on the whole workspace or on one test project path inside it, optionally with a VSTest filter such as 'FullyQualifiedName~MyClass'. Returns passed/failed/skipped counts and the failed tests (name, short message, first stack-frame file:line), capped at 30. If the build fails, returns the build diagnostics instead.", RunTests),
        };
        tools.AddRange(NavigationTools());
        tools.AddRange(TestingTools());
        tools.AddRange(ProjectTools());
        tools.AddRange(NuGetTools());
        tools.AddRange(GeneratorTools());
        tools.AddRange(EfTools());
        tools.AddRange(KnowledgeTools());
        tools.AddRange(LessonsTools());
        tools.AddRange(OpenSpecTools());
        tools.AddRange(PlanVerifyTools());
        tools.AddRange(ExploreTools());
        tools.AddRange(RepoMapTools());
        return tools.Select(Wrap).ToList();
    }

    private static AITool Wrap(AIFunction f) => ToolNames.AlwaysApproval.Contains(f.Name) || f.Name == ToolNames.RunShell
        ? new ApprovalRequiredAIFunction(f)
        : f;

    private static AIFunction Fn(string name, string description, Delegate d) =>
        AIFunctionFactory.Create(d, new AIFunctionFactoryOptions { Name = name, Description = description });

    private static string Render<T>(Result<T> r, Func<T, string> f) => r.IsFailure ? ToolOutput.Error(r.Error!) : f(r.Value);

    private static SymbolRef Sym(string? path, int? line, int? column, string? qualified_name) => new(Blank(path), line, column, Blank(qualified_name));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private async Task<string> Preview(IRequest<Result<RefactoringPreview>> request, CancellationToken ct)
    {
        var r = await mediator.Send(request, ct).ConfigureAwait(false);
        if (r.IsSuccess) previews.Store(r.Value.PreviewId, ToolOutput.PreviewDiffText(r.Value));
        return Render(r, ToolOutput.Preview);
    }

    // ---- files ----
    private async Task<string> ReadFile([Description("Path relative to the workspace root.")] string path,
        [Description("First line to read (1-based). Default 1.")] int? offset_line = null,
        [Description("Maximum number of lines to return.")] int? max_lines = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ReadFileQuery(path, offset_line, max_lines), ct), f => ToolOutput.File(f, offset_line));

    private async Task<string> WriteFile([Description("Path relative to the workspace root.")] string path,
        [Description("Complete new file content.")] string content, CancellationToken ct = default) =>
        Render(await mediator.Send(new WriteFileCommand(path, content), ct), _ => $"Wrote {content.Length} characters to {path}.");

    private async Task<string> EditFile([Description("Path relative to the workspace root.")] string path,
        [Description("Exact text to find.")] string old_text, [Description("Replacement text.")] string new_text,
        [Description("Replace every occurrence instead of requiring exactly one.")] bool replace_all = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new EditFileCommand(path, old_text, new_text, replace_all), ct), d => "Edited " + ToolOutput.Bound(ToolOutput.Diff(d)));

    private async Task<string> Glob([Description("Glob pattern, e.g. 'src/**/*.cs'.")] string pattern, CancellationToken ct = default) =>
        Render(await mediator.Send(new GlobFilesQuery(pattern), ct), m => ToolOutput.Lines(m.Select(x => x.Path), "No files matched."));

    private async Task<string> Grep([Description("Regular expression.")] string pattern,
        [Description("Optional glob restricting the searched files.")] string? glob = null,
        [Description("Case-insensitive match.")] bool ignore_case = false,
        [Description("Maximum number of matches (default 200).")] int max_results = 200, CancellationToken ct = default) =>
        Render(await mediator.Send(new GrepFilesQuery(new GrepOptions(pattern, Blank(glob), ignore_case, max_results)), ct),
            m => ToolOutput.Lines(m.Select(x => $"{x.Path}:{x.Line}: {x.Text.Trim()}"), "No matches.",
                "narrow with a stricter pattern or the glob parameter, or raise max_results"));

    // ---- shell ----
    private async Task<string> RunShell([Description("Command line to run.")] string command,
        [Description("Working directory relative to the workspace root (default: root).")] string? working_directory = null,
        [Description("Timeout in seconds (default from settings).")] int? timeout_seconds = null, CancellationToken ct = default)
    {
        var timeout = timeout_seconds is > 0 ? TimeSpan.FromSeconds(timeout_seconds.Value) : (TimeSpan?)null;
        var r = await mediator.Send(new RunShellCommand(command, Blank(working_directory), timeout), ct).ConfigureAwait(false);
        return Render(r, s => ToolOutput.BoundHeadTail(
            $"exit code: {s.ExitCode}{(s.TimedOut ? " (timed out and killed)" : "")}{(s.OutputTruncated ? " (results truncated: output was cut at the byte limit; only the beginning was captured)" : "")}\n{ToolOutput.CollapseRepeats(s.Output)}",
            hint: "re-run with a narrower command (e.g. pipe through grep/head/tail, or redirect to a file and read it with read_file offset_line)"));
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
    private async Task<string> FindSymbols([Description("Symbol name or part of it.")] string query, CancellationToken ct = default) =>
        Render(await mediator.Send(new FindSymbolsQuery(query), ct), ToolOutput.Symbols);

    private async Task<string> GoToDefinition([Description("File path (with line and column).")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GoToDefinitionQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.Symbol);

    private async Task<string> FindReferences([Description("File path (with line and column).")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new FindReferencesQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.References);

    private async Task<string> GetOutline([Description("C# file path.")] string path, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetOutlineQuery(path), ct), ToolOutput.Outline);

    private async Task<string> GetTypeHierarchy([Description("File path (with line and column).")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified type name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetTypeHierarchyQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.Symbols);

    private async Task<string> GetDiagnostics([Description("File, .csproj, or omit for the whole solution.")] string? path = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetDiagnosticsQuery(Blank(path)), ct), ToolOutput.Diagnostics);

    // ---- refactorings ----
    private Task<string> PreviewRename([Description("File path (with line and column).")] string? path, [Description("1-based line.")] int? line,
        [Description("1-based column.")] int? column, [Description("New symbol name.")] string new_name,
        [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewRenameQuery(Sym(path, line, column, qualified_name), new_name), ct);

    private Task<string> PreviewExtractMethod([Description("C# file path.")] string path, [Description("First line of the selection (1-based).")] int start_line,
        [Description("Last line of the selection (1-based, inclusive).")] int end_line, [Description("Name of the new method.")] string method_name, CancellationToken ct = default) =>
        Preview(new PreviewExtractMethodQuery(path, start_line, end_line, method_name), ct);

    private Task<string> PreviewChangeSignature([Description("File path (with line and column) of the method.")] string? path, [Description("1-based line.")] int? line,
        [Description("1-based column.")] int? column, [Description("Full new method signature, e.g. 'int Add(int a, int b, int c = 0)'.")] string new_signature,
        [Description("Fully qualified method name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewChangeSignatureQuery(Sym(path, line, column, qualified_name), new_signature), ct);

    private Task<string> PreviewOrganizeUsings([Description("C# file path.")] string path, CancellationToken ct = default) =>
        Preview(new PreviewOrganizeUsingsQuery(path), ct);

    private Task<string> PreviewApplyCodeFix([Description("C# file path.")] string path, [Description("Diagnostic id, e.g. CS0219.")] string diagnostic_id,
        [Description("1-based line of the diagnostic.")] int line, CancellationToken ct = default) =>
        Preview(new PreviewApplyCodeFixQuery(path, diagnostic_id, line), ct);

    private Task<string> PreviewExtractInterface([Description("File path (with line and column) of the class.")] string? path, [Description("1-based line.")] int? line,
        [Description("1-based column.")] int? column, [Description("Name of the new interface, e.g. 'IOrderService'.")] string interface_name,
        [Description("Only extract these members (by name; indexer is 'this'). Default: all public instance members.")] string[]? members = null,
        [Description("Fully qualified class name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewExtractInterfaceQuery(Sym(path, line, column, qualified_name), interface_name, members), ct);

    private Task<string> PreviewMoveTypeToFile([Description("C# file path declaring several types.")] string path, [Description("Name of the top-level type to move.")] string type_name, CancellationToken ct = default) =>
        Preview(new PreviewMoveTypeToFileQuery(path, type_name), ct);

    private Task<string> PreviewRenameFileToType([Description("C# file path.")] string path, CancellationToken ct = default) =>
        Preview(new PreviewRenameFileToTypeQuery(path), ct);

    private Task<string> PreviewGenerateTestSkeleton([Description("File path (with line and column) of the class or method.")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewGenerateTestSkeletonQuery(Sym(path, line, column, qualified_name)), ct);

    private async Task<string> ApplyRefactoring([Description("Id returned by a preview_* refactoring tool.")] string preview_id, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplyRefactoringCommand(preview_id), ct), a => $"Applied. Changed files: {string.Join(", ", a.ChangedFiles)}");

    private Task<string> PreviewReplaceMember([Description("C# file path.")] string path, [Description("Name of the member to replace.")] string member_name,
        [Description("Complete new member source.")] string new_member_source, CancellationToken ct = default) =>
        Preview(new PreviewReplaceMemberQuery(path, member_name, new_member_source), ct);

    private Task<string> PreviewInsertMember([Description("C# file path.")] string path, [Description("Name of the containing type.")] string type_name,
        [Description("Member source to insert.")] string member_source, CancellationToken ct = default) =>
        Preview(new PreviewInsertMemberQuery(path, type_name, member_source), ct);

    private Task<string> PreviewRemoveMember([Description("C# file path.")] string path, [Description("Name of the containing type.")] string type_name,
        [Description("Name of the member to remove.")] string member_name, CancellationToken ct = default) =>
        Preview(new PreviewRemoveMemberQuery(path, type_name, member_name), ct);

    private async Task<string> ApplySyntaxEdit([Description("Id returned by a preview_replace/insert/remove_member tool.")] string preview_id, CancellationToken ct = default) =>
        Render(await mediator.Send(new ApplySyntaxEditCommand(preview_id), ct), a => $"Applied. Changed files: {string.Join(", ", a.ChangedFiles)}");

    // ---- build and test ----
    private async Task<string> BuildProject([Description("Optional .csproj/.sln/.slnx or directory path relative to the workspace root (default: the workspace).")] string? project = null,
        [Description("Optional build configuration, e.g. Debug or Release.")] string? configuration = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new BuildProjectQuery(Blank(project), Blank(configuration)), ct), BuildToolOutput.Build);

    private async Task<string> RunTests([Description("Optional test project/solution path relative to the workspace root (default: the workspace).")] string? project = null,
        [Description("Optional VSTest filter, e.g. 'FullyQualifiedName~MyClass' or 'Name=MyTest'. No '&', '|', quotes or shell metacharacters.")] string? filter = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new RunTestsQuery(Blank(project), Blank(filter)), ct), BuildToolOutput.Tests);
}
