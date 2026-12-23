using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Refactoring.Internal;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Refactoring;

internal sealed class SyntaxEditorService(PreviewFactory previews, ChangeApplier applier, IWorkspaceRoot root) : ISyntaxEditor
{
    public Task<Result<RefactoringPreview>> PreviewEditMembersAsync(IReadOnlyList<MemberEdit> edits, CancellationToken ct) =>
        previews.RunAsync(edits.Count == 1 ? Describe(edits[0]) : $"{edits.Count} member edits:\n  {string.Join("\n  ", edits.Select(Describe))}",
            Batch.ScopeFor(root, edits.Select(e => e.Path)), async ctx =>
            {
                var solution = ctx.Lease.Solution;
                var refusals = new List<(int, Error)>();
                for (var i = 0; i < edits.Count; i++)
                {
                    var doc = ctx.GetDocument(edits[i].Path);
                    // The document as the edits before this one left it.
                    var edited = doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await RunAsync(solution.GetDocument(doc.Value.Id)!, edits[i], ct);
                    if (edited.IsFailure) refusals.Add((i, edited.Error!));
                    else solution = edited.Value;
                }
                return refusals.Count > 0 ? Result<Solution>.Fail(Batch.Refused(refusals, edits.Count)) : solution;
            }, ct);

    public Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct) => applier.ApplyAsync([previewId], ct);

    private static Task<Result<Solution>> RunAsync(Document doc, MemberEdit e, CancellationToken ct) => e.Op switch
    {
        MemberEdit.Replace => MemberEdits.ReplaceAsync(doc, e.Type, e.Member ?? "", e.Source ?? "", ct),
        MemberEdit.Insert => MemberEdits.InsertAsync(doc, e.Type ?? "", e.Source ?? "", ct),
        MemberEdit.Remove => MemberEdits.RemoveAsync(doc, e.Type, e.Member ?? "", ct),
        _ => Task.FromResult(Result<Solution>.Fail("syntax.unsupported", $"Unknown op '{e.Op}'.")),
    };

    private static string Describe(MemberEdit e) => e.Op switch
    {
        MemberEdit.Replace => $"Replace member '{e.Member}' in {e.Path}",
        MemberEdit.Insert => $"Insert member into '{e.Type}' in {e.Path}",
        _ => $"Remove member '{e.Member}'{(e.Type is null ? "" : $" from '{e.Type}'")} in {e.Path}",
    };
}
