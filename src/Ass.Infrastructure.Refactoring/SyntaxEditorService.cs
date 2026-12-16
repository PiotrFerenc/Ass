using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Refactoring.Internal;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Refactoring;

internal sealed class SyntaxEditorService(PreviewFactory previews, ChangeApplier applier, IWorkspaceRoot root) : ISyntaxEditor
{
    public Task<Result<RefactoringPreview>> PreviewReplaceMemberAsync(string path, string memberName, string newMemberSource, CancellationToken ct) =>
        Run($"Replace member '{memberName}' in {path}", path, (d, c) => MemberEdits.ReplaceAsync(d, memberName, newMemberSource, c), ct);

    public Task<Result<RefactoringPreview>> PreviewInsertMemberAsync(string path, string typeName, string memberSource, CancellationToken ct) =>
        Run($"Insert member into '{typeName}' in {path}", path, (d, c) => MemberEdits.InsertAsync(d, typeName, memberSource, c), ct);

    public Task<Result<RefactoringPreview>> PreviewRemoveMemberAsync(string path, string typeName, string memberName, CancellationToken ct) =>
        Run($"Remove member '{memberName}' from '{typeName}' in {path}", path, (d, c) => MemberEdits.RemoveAsync(d, typeName, memberName, c), ct);

    public Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct) => applier.ApplyAsync(previewId, ct);

    private Task<Result<RefactoringPreview>> Run(string description, string path, Func<Document, CancellationToken, Task<Result<Solution>>> op, CancellationToken ct)
    {
        var r = root.Resolve(path);
        var scope = r.IsSuccess ? WorkspaceScope.ProjectContaining(r.Value) : WorkspaceScope.WholeSolution;
        return previews.RunAsync(description, scope, async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await op(doc.Value, ct);
        }, ct);
    }
}
