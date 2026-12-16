using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Application.Abstractions;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Apply step shared by IRefactoringService and ISyntaxEditor (FR-R5).</summary>
internal sealed class ChangeApplier(IWorkspaceService workspace, IWorkspaceRoot root, IPreviewStore store)
{
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    public async Task<Result<AppliedRefactoring>> ApplyAsync(string previewId, CancellationToken ct)
    {
        await _applyLock.WaitAsync(ct);
        try
        {
            if (!store.TryGet(previewId, out var pending) || pending is null)
                return Result<AppliedRefactoring>.Fail("refactoring.unknown_preview", $"Preview '{previewId}' does not exist or has expired.");

            // Validate everything before writing anything.
            var prepared = new List<(FileChange Change, byte[] Bytes)>();
            foreach (var file in pending.Files)
            {
                var resolved = root.Resolve(file.AbsolutePath);
                if (resolved.IsFailure) return Result<AppliedRefactoring>.Fail(resolved.Error!);
                if (!File.Exists(file.AbsolutePath))
                    return Result<AppliedRefactoring>.Fail("refactoring.stale", $"File '{file.RelativePath}' no longer exists.");
                var current = await File.ReadAllBytesAsync(file.AbsolutePath, ct);
                var fp = PreviewFactory.Fingerprint(file.AbsolutePath, current);
                if (fp.Hash != file.Fingerprint.Hash)
                    return Result<AppliedRefactoring>.Fail("refactoring.stale", $"File '{file.RelativePath}' changed after the preview; run the preview again.");
                var decoded = TextFormat.Decode(current);
                prepared.Add((file, TextFormat.Encode(file.NewText, decoded.Encoding)));
            }

            var written = new List<string>();
            foreach (var (change, bytes) in prepared)
            {
                try { await File.WriteAllBytesAsync(change.AbsolutePath, bytes, ct); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Result<AppliedRefactoring>.Fail("refactoring.write_failed", $"Failed to write '{change.RelativePath}': {ex.Message}");
                }
                workspace.NotifyFileWritten(change.AbsolutePath, change.NewText);
                written.Add(change.RelativePath);
            }

            store.Remove(previewId);
            return new AppliedRefactoring(previewId, written);
        }
        finally { _applyLock.Release(); }
    }
}
