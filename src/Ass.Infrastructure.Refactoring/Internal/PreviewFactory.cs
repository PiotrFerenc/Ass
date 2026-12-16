using System.Security.Cryptography;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Context handed to an operation: the leased solution plus root-aware helpers.</summary>
internal sealed record OperationContext(IWorkspaceLease Lease, IWorkspaceRoot Root)
{
    public Result<Document> GetDocument(string path)
    {
        var resolved = Root.Resolve(path);
        if (resolved.IsFailure) return Result<Document>.Fail(resolved.Error!);
        var doc = Lease.FindDocument(resolved.Value);
        return doc is null
            ? Result<Document>.Fail("file.not_in_workspace", $"File '{path}' is not part of the loaded workspace.")
            : doc;
    }
}

/// <summary>
/// Shared preview pipeline (FR-R5): runs an operation that produces a new Solution, converts it to diffs and
/// a pending change set with file fingerprints. Nothing is written to disk.
/// </summary>
internal sealed class PreviewFactory(IWorkspaceService workspace, IWorkspaceRoot root, IPreviewStore store)
{
    public async Task<Result<RefactoringPreview>> RunAsync(
        string description, WorkspaceScope scope,
        Func<OperationContext, Task<Result<Solution>>> operation, CancellationToken ct)
    {
        IWorkspaceLease lease;
        try { lease = await workspace.AcquireAsync(scope, ct); }
        catch (OperationCanceledException) { throw; }
        catch (WorkspaceLoadException ex) { return Result<RefactoringPreview>.Fail(ex.Error); }
        catch (Exception ex) { return Result<RefactoringPreview>.Fail("workspace.unavailable", ex.Message); }

        await using (lease)
        {
            Result<Solution> produced;
            try { produced = await operation(new OperationContext(lease, root)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return Result<RefactoringPreview>.Fail("refactoring.failed", ex.Message); }
            if (produced.IsFailure) return Result<RefactoringPreview>.Fail(produced.Error!);
            return await BuildAsync(description, lease.Solution, produced.Value, ct);
        }
    }

    private async Task<Result<RefactoringPreview>> BuildAsync(string description, Solution before, Solution after, CancellationToken ct)
    {
        var solutionChanges = after.GetChanges(before);
        if (solutionChanges.GetAddedProjects().Any() || solutionChanges.GetRemovedProjects().Any())
            return Result<RefactoringPreview>.Fail("refactoring.unsupported", "The refactoring adds or removes projects.");

        var changedDocs = new Dictionary<string, Document>(StringComparer.Ordinal);
        foreach (var pc in solutionChanges.GetProjectChanges())
        {
            if (pc.GetAddedDocuments().Any() || pc.GetRemovedDocuments().Any())
                return Result<RefactoringPreview>.Fail("refactoring.unsupported", "The refactoring adds or removes documents.");
            foreach (var docId in pc.GetChangedDocuments())
            {
                var doc = after.GetDocument(docId)!;
                if (doc.FilePath is null) continue;
                changedDocs.TryAdd(doc.FilePath, doc);
            }
        }
        if (changedDocs.Count == 0)
            return Result<RefactoringPreview>.Fail("refactoring.no_changes", "The refactoring produced no changes.");

        var files = new List<FileChange>();
        var diffs = new List<FileDiff>();
        foreach (var (path, doc) in changedDocs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var resolved = root.Resolve(path);
            if (resolved.IsFailure) return Result<RefactoringPreview>.Fail(resolved.Error!);
            var abs = resolved.Value;
            if (!File.Exists(abs))
                return Result<RefactoringPreview>.Fail("file.not_found", $"File '{root.ToRelative(abs)}' does not exist on disk.");

            var bytes = await File.ReadAllBytesAsync(abs, ct);
            var fingerprint = Fingerprint(abs, bytes);
            var disk = TextFormat.Decode(bytes);
            var newText = TextFormat.NormalizeLineEndings((await doc.GetTextAsync(ct)).ToString(), disk.LineEnding);

            var originalDoc = before.GetDocument(doc.Id);
            if (originalDoc is not null)
            {
                var wsText = (await originalDoc.GetTextAsync(ct)).ToString();
                if (TextFormat.NormalizeLineEndings(wsText, "\n") != TextFormat.NormalizeLineEndings(disk.Text, "\n"))
                    return Result<RefactoringPreview>.Fail("refactoring.stale",
                        $"File '{root.ToRelative(abs)}' on disk differs from the loaded workspace; retry after the workspace reloads.");
            }

            var rel = root.ToRelative(abs);
            if (newText == disk.Text) continue;
            var (diff, added, removed) = UnifiedDiff.Create(rel, disk.Text, newText);
            diffs.Add(new FileDiff(rel, diff, added, removed));
            files.Add(new FileChange(abs, rel, newText, fingerprint));
        }
        if (files.Count == 0)
            return Result<RefactoringPreview>.Fail("refactoring.no_changes", "The refactoring produced no changes.");

        var id = store.NewId();
        store.Add(new PendingChange(id, description, files, DateTimeOffset.UtcNow));
        return new RefactoringPreview(id, description, diffs);
    }

    public static FileFingerprint Fingerprint(string absolutePath, byte[] bytes) =>
        new(Convert.ToHexString(SHA256.HashData(bytes)), File.GetLastWriteTimeUtc(absolutePath));
}
