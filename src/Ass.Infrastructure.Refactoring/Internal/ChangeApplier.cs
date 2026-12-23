using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Application.Abstractions;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Apply step shared by IRefactoringService and ISyntaxEditor (FR-R5).</summary>
internal sealed class ChangeApplier(IWorkspaceService workspace, IWorkspaceRoot root, IPreviewStore store)
{
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    /// <summary>
    /// Writes one or more previews together. They were computed independently of each other, so two of them must not touch the same file.
    /// Everything is checked before anything is written.
    /// </summary>
    public async Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> previewIds, CancellationToken ct)
    {
        await _applyLock.WaitAsync(ct);
        try
        {
            var prepared = new List<(FileChange Change, byte[] Bytes)>();
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            var refusals = new List<(string Id, Error Error)>();
            foreach (var id in previewIds)
            {
                if (!store.TryGet(id, out var pending) || pending is null)
                {
                    refusals.Add((id, Error.Of("refactoring.unknown_preview", $"Preview '{id}' does not exist or has expired.")));
                    continue;
                }
                foreach (var file in pending.Files)
                {
                    var clash = new[] { file.AbsolutePath, file.SourceAbsolutePath }.OfType<string>().FirstOrDefault(p => !owners.TryAdd(p, id) && owners[p] != id);
                    if (clash is not null)
                    {
                        refusals.Add((id, Error.Of("refactoring.conflict", $"It changes '{root.ToRelative(clash)}', and so does {owners[clash]}; apply one of them, then preview the other again.")));
                        break;
                    }
                    var ready = await PrepareAsync(file, ct);
                    if (ready.IsFailure) { refusals.Add((id, ready.Error!)); break; }
                    prepared.Add((file, ready.Value));
                }
            }
            if (refusals.Count > 0)
                return Result<AppliedRefactoring>.Fail(previewIds.Count == 1 ? refusals[0].Error : Error.Of("refactoring.batch_refused",
                    $"Nothing was applied; {refusals.Count} of {previewIds.Count} previews are refused:" + string.Concat(refusals.Select(r => $"\n  {r.Id}: [{r.Error.Code}] {r.Error.Message}"))));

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

            foreach (var id in previewIds) store.Remove(id);
            return new AppliedRefactoring(string.Join(", ", previewIds), written);
        }
        finally { _applyLock.Release(); }
    }

    /// <summary>The bytes to write for a file that is still in the state of the preview; empty for a rename that keeps the content.</summary>
    private async Task<Result<byte[]>> PrepareAsync(FileChange file, CancellationToken ct)
    {
        static Result<byte[]> Fail(string code, string message) => Result<byte[]>.Fail(code, message);
        var resolved = root.Resolve(file.AbsolutePath);
        if (resolved.IsFailure) return Result<byte[]>.Fail(resolved.Error!);
        if (file.Kind != FileChangeKind.Modify && (File.Exists(file.AbsolutePath) || Directory.Exists(file.AbsolutePath)) && (file.Kind == FileChangeKind.Create || File.Exists(file.SourceAbsolutePath)))
            return Fail("refactoring.target_exists", $"Target '{file.RelativePath}' already exists; it is never overwritten.");
        if (file.Kind == FileChangeKind.Create) return TextFormat.Encode(file.NewText, new System.Text.UTF8Encoding(false));

        var (source, name) = file.Kind == FileChangeKind.Rename ? (file.SourceAbsolutePath ?? "", file.SourceRelativePath) : (file.AbsolutePath, file.RelativePath);
        var src = root.Resolve(source);
        if (src.IsFailure) return Result<byte[]>.Fail(src.Error!);
        if (!File.Exists(source)) return Fail("refactoring.stale", $"File '{name}' no longer exists.");
        var current = await File.ReadAllBytesAsync(source, ct);
        if (PreviewFactory.Fingerprint(source, current).Hash != file.Fingerprint!.Hash)
            return Fail("refactoring.stale", $"File '{name}' changed after the preview; run the preview again.");
        var decoded = TextFormat.Decode(current);
        return file.Kind == FileChangeKind.Rename && decoded.Text == file.NewText ? Array.Empty<byte>() : TextFormat.Encode(file.NewText, decoded.Encoding);
    }
}
