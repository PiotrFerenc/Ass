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
                switch (file.Kind)
                {
                    case FileChangeKind.Create:
                        if (File.Exists(file.AbsolutePath) || Directory.Exists(file.AbsolutePath))
                            return Result<AppliedRefactoring>.Fail("refactoring.target_exists", $"Target '{file.RelativePath}' already exists; it is never overwritten.");
                        prepared.Add((file, TextFormat.Encode(file.NewText, new System.Text.UTF8Encoding(false))));
                        break;
                    case FileChangeKind.Rename:
                    {
                        var source = file.SourceAbsolutePath ?? "";
                        var src = root.Resolve(source);
                        if (src.IsFailure) return Result<AppliedRefactoring>.Fail(src.Error!);
                        if (!File.Exists(source))
                            return Result<AppliedRefactoring>.Fail("refactoring.stale", $"File '{file.SourceRelativePath}' no longer exists.");
                        if (File.Exists(file.AbsolutePath) || Directory.Exists(file.AbsolutePath))
                            return Result<AppliedRefactoring>.Fail("refactoring.target_exists", $"Target '{file.RelativePath}' already exists; it is never overwritten.");
                        var cur = await File.ReadAllBytesAsync(source, ct);
                        if (PreviewFactory.Fingerprint(source, cur).Hash != file.Fingerprint!.Hash)
                            return Result<AppliedRefactoring>.Fail("refactoring.stale", $"File '{file.SourceRelativePath}' changed after the preview; run the preview again.");
                        // No bytes: the content stays as it is and only the path changes.
                        var text = TextFormat.Decode(cur);
                        prepared.Add((file, text.Text == file.NewText ? [] : TextFormat.Encode(file.NewText, text.Encoding)));
                        break;
                    }
                    default:
                    {
                        if (!File.Exists(file.AbsolutePath))
                            return Result<AppliedRefactoring>.Fail("refactoring.stale", $"File '{file.RelativePath}' no longer exists.");
                        var current = await File.ReadAllBytesAsync(file.AbsolutePath, ct);
                        var fp = PreviewFactory.Fingerprint(file.AbsolutePath, current);
                        if (fp.Hash != file.Fingerprint!.Hash)
                            return Result<AppliedRefactoring>.Fail("refactoring.stale", $"File '{file.RelativePath}' changed after the preview; run the preview again.");
                        var decoded = TextFormat.Decode(current);
                        prepared.Add((file, TextFormat.Encode(file.NewText, decoded.Encoding)));
                        break;
                    }
                }
            }

            // Not cancelled between two files: a cancelled call reports nothing, and half a refactoring would go unnoticed.
            ct.ThrowIfCancellationRequested();
            var written = new List<string>();
            foreach (var (change, bytes) in prepared.OrderBy(p => p.Change.Kind))
            {
                try
                {
                    switch (change.Kind)
                    {
                        case FileChangeKind.Create:
                            await using (var fs = new FileStream(change.AbsolutePath, FileMode.CreateNew, FileAccess.Write))
                                await fs.WriteAsync(bytes, CancellationToken.None);
                            workspace.NotifyFileWritten(change.AbsolutePath, change.NewText);
                            break;
                        case FileChangeKind.Rename:
                            Directory.CreateDirectory(Path.GetDirectoryName(change.AbsolutePath)!);
                            File.Move(change.SourceAbsolutePath!, change.AbsolutePath, overwrite: false);
                            if (bytes.Length > 0) await File.WriteAllBytesAsync(change.AbsolutePath, bytes, CancellationToken.None);
                            // the workspace renames the document in place when it can
                            workspace.NotifyFileRenamed(change.SourceAbsolutePath!, change.AbsolutePath);
                            if (bytes.Length > 0) workspace.NotifyFileWritten(change.AbsolutePath, change.NewText);
                            break;
                        default:
                            await File.WriteAllBytesAsync(change.AbsolutePath, bytes, CancellationToken.None);
                            workspace.NotifyFileWritten(change.AbsolutePath, change.NewText);
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Result<AppliedRefactoring>.Fail("refactoring.write_failed", $"Failed to write '{change.RelativePath}': {ex.Message} "
                        + (written.Count == 0 ? "No other file was changed." : $"Already changed: {string.Join(", ", written)}. The other files were not touched."));
                }
                written.Add(change.RelativePath);
            }

            store.Remove(previewId);
            return new AppliedRefactoring(previewId, written);
        }
        finally { _applyLock.Release(); }
    }
}
