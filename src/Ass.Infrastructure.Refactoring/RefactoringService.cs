using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Refactoring.Internal;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Refactoring;

internal sealed class RefactoringService(PreviewFactory previews, ChangeApplier applier, IWorkspaceRoot root) : IRefactoringService
{
    public Task<Result<RefactoringPreview>> PreviewRenameAsync(IReadOnlyList<SymbolRename> renames, CancellationToken ct) =>
        previews.RunAsync(renames.Count == 1 ? $"Rename to '{renames[0].NewName}'" : $"Rename {renames.Count} symbols:{string.Concat(renames.Select(r => $"\n  {Describe(r.Symbol)} to '{r.NewName}'"))}",
            WorkspaceScope.WholeSolution, ctx => RenameSymbols.RunAsync(ctx, renames, ct), ct);

    private static string Describe(SymbolRef symbol) => symbol.Path is null ? $"'{symbol.QualifiedName}'" : $"{symbol.Path}:{symbol.Line}:{symbol.Column}";

    public Task<Result<RefactoringPreview>> PreviewExtractMethodAsync(string path, int startLine, int endLine, string methodName, CancellationToken ct) =>
        previews.RunAsync($"Extract method '{methodName}' from {path}:{startLine}-{endLine}", ScopeFor(path), async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await ExtractMethod.RunAsync(doc.Value, startLine, endLine, methodName, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewChangeSignatureAsync(SymbolRef method, string newSignature, CancellationToken ct) =>
        previews.RunAsync("Change signature", WorkspaceScope.WholeSolution, ctx => ChangeSignature.RunAsync(ctx, method, newSignature, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewOrganizeUsingsAsync(IReadOnlyList<string> paths, CancellationToken ct) =>
        previews.RunAsync(paths.Count == 1 ? $"Organize usings in {paths[0]}" : $"Organize usings in {paths.Count} files", Batch.ScopeFor(root, paths),
            ctx => OrganizeUsings.RunAsync(ctx, paths, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewApplyCodeFixAsync(string path, string diagnosticId, int? line, CancellationToken ct) =>
        line is { } single ? PreviewSingleFixAsync(path, diagnosticId, single, ct) : PreviewFixAllAsync(path, diagnosticId, ct);

    private Task<Result<RefactoringPreview>> PreviewFixAllAsync(string path, string diagnosticId, CancellationToken ct)
    {
        var found = 0;
        return previews.RunAsync($"Code fix {diagnosticId} everywhere in {path}", ScopeFor(path), async ctx =>
        {
            var fix = await FixAll.RunAsync(ctx, path, diagnosticId, ct);
            if (fix.IsFailure) return Result<Solution>.Fail(fix.Error!);
            found = fix.Value.Found;
            return fix.Value.Solution;
        }, ct, () => $"{found} occurrence(s) found; run get_diagnostics after applying to see any the fix left out");
    }

    private Task<Result<RefactoringPreview>> PreviewSingleFixAsync(string path, string diagnosticId, int line, CancellationToken ct) =>
        previews.RunAsync($"Code fix {diagnosticId} in {path}:{line}", ScopeFor(path), async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await CodeFixes.RunAsync(doc.Value, diagnosticId, line, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewExtractInterfaceAsync(SymbolRef type, string interfaceName, IReadOnlyList<string>? members, CancellationToken ct) =>
        previews.PlanAsync($"Extract interface '{interfaceName}'", WorkspaceScope.WholeSolution, ctx => FileRefactorings.ExtractInterfaceAsync(ctx, type, interfaceName, members, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewMoveTypesToFilesAsync(string path, IReadOnlyList<string> typeNames, CancellationToken ct) =>
        previews.PlanAsync($"Move {(typeNames.Count == 1 ? "type" : "types")} {string.Join(", ", typeNames.Select(t => $"'{t}'"))} out of {path}", ScopeFor(path), ctx => FileRefactorings.MoveTypesToFilesAsync(ctx, path, typeNames, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewRenameFileToTypeAsync(string path, CancellationToken ct) =>
        previews.PlanAsync($"Rename file {path} to match its type", ScopeFor(path), ctx => FileRefactorings.RenameFileToTypeAsync(ctx, path, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewMoveFilesAsync(IReadOnlyList<FileMove> moves, CancellationToken ct) =>
        previews.PlanAsync(moves.Count == 1 ? $"Move {moves[0].Path} to {moves[0].Destination}" : $"Move {moves.Count} entries:{string.Concat(moves.Select(m => $"\n  {m.Path} to {m.Destination}"))}",
            WorkspaceScope.WholeSolution, ctx => MoveFiles.RunAsync(ctx, moves, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewGenerateTestSkeletonAsync(SymbolRef target, CancellationToken ct) =>
        previews.PlanAsync("Generate test skeleton", WorkspaceScope.WholeSolution, ctx => FileRefactorings.GenerateTestSkeletonAsync(ctx, target, ct), ct);

    public Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> previewIds, CancellationToken ct) => applier.ApplyAsync(previewIds, ct);

    private WorkspaceScope ScopeFor(string path)
    {
        var r = root.Resolve(path);
        return r.IsSuccess ? WorkspaceScope.ProjectContaining(r.Value) : WorkspaceScope.WholeSolution;
    }
}
