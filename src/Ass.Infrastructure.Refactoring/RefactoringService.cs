using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Refactoring.Internal;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Rename;

namespace Ass.Infrastructure.Refactoring;

internal sealed class RefactoringService(PreviewFactory previews, ChangeApplier applier, IWorkspaceRoot root) : IRefactoringService
{
    public Task<Result<RefactoringPreview>> PreviewRenameAsync(SymbolRef symbol, string newName, CancellationToken ct) =>
        previews.RunAsync($"Rename to '{newName}'", WorkspaceScope.WholeSolution, async ctx =>
        {
            if (!SyntaxFacts.IsValidIdentifier(newName))
                return Result<Solution>.Fail("refactoring.invalid_name", $"'{newName}' is not a valid identifier.");
            var resolved = await SymbolResolver.ResolveAsync(ctx, symbol, ct);
            if (resolved.IsFailure) return Result<Solution>.Fail(resolved.Error!);
            return await Renamer.RenameSymbolAsync(ctx.Lease.Solution, resolved.Value, new SymbolRenameOptions(), newName, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewExtractMethodAsync(string path, int startLine, int endLine, string methodName, CancellationToken ct) =>
        previews.RunAsync($"Extract method '{methodName}' from {path}:{startLine}-{endLine}", ScopeFor(path), async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await ExtractMethod.RunAsync(doc.Value, startLine, endLine, methodName, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewChangeSignatureAsync(SymbolRef method, string newSignature, CancellationToken ct) =>
        previews.RunAsync("Change signature", WorkspaceScope.WholeSolution, ctx => ChangeSignature.RunAsync(ctx, method, newSignature, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewOrganizeUsingsAsync(string path, CancellationToken ct) =>
        previews.RunAsync($"Organize usings in {path}", ScopeFor(path), async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await OrganizeUsings.RunAsync(doc.Value, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewApplyCodeFixAsync(string path, string diagnosticId, int line, CancellationToken ct) =>
        previews.RunAsync($"Code fix {diagnosticId} in {path}:{line}", ScopeFor(path), async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await CodeFixes.RunAsync(doc.Value, diagnosticId, line, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewExtractInterfaceAsync(SymbolRef type, string interfaceName, IReadOnlyList<string>? members, CancellationToken ct) =>
        previews.PlanAsync($"Extract interface '{interfaceName}'", WorkspaceScope.WholeSolution, ctx => FileRefactorings.ExtractInterfaceAsync(ctx, type, interfaceName, members, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewMoveTypeToFileAsync(string path, string typeName, CancellationToken ct) =>
        previews.PlanAsync($"Move type '{typeName}' out of {path}", ScopeFor(path), ctx => FileRefactorings.MoveTypeToFileAsync(ctx, path, typeName, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewRenameFileToTypeAsync(string path, CancellationToken ct) =>
        previews.PlanAsync($"Rename file {path} to match its type", ScopeFor(path), ctx => FileRefactorings.RenameFileToTypeAsync(ctx, path, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewMoveFileAsync(string path, string destination, string? newNamespace, CancellationToken ct) =>
        previews.PlanAsync($"Move file {path} to {destination}", WorkspaceScope.WholeSolution, ctx => MoveFile.RunAsync(ctx, path, destination, newNamespace, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewGenerateTestSkeletonAsync(SymbolRef target, CancellationToken ct) =>
        previews.PlanAsync("Generate test skeleton", WorkspaceScope.WholeSolution, ctx => FileRefactorings.GenerateTestSkeletonAsync(ctx, target, ct), ct);

    public Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct) => applier.ApplyAsync(previewId, ct);

    private WorkspaceScope ScopeFor(string path)
    {
        var r = root.Resolve(path);
        return r.IsSuccess ? WorkspaceScope.ProjectContaining(r.Value) : WorkspaceScope.WholeSolution;
    }
}
