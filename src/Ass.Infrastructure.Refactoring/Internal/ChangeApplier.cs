using Ass.Application.Common;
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
            var changes = new List<(string Id, FileChange Change)>();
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
                    changes.Add((id, file));
                }
            }
            var ready = await Bounded.ComputeAsync(changes, Bounded.Files, (c, token) => PrepareAsync(c.Change, token), ct);
            for (var i = 0; i < ready.Length; i++)
                if (ready[i].IsFailure && refusals.TrueForAll(r => r.Id != changes[i].Id)) refusals.Add((changes[i].Id, ready[i].Error!));
            var order = previewIds.ToArray();
            if (refusals.Count > 0)
                return Result<AppliedRefactoring>.Fail(previewIds.Count == 1 ? refusals[0].Error : Error.Of("refactoring.batch_refused",
                    $"Nothing was applied; {refusals.Count} of {previewIds.Count} previews are refused:" + string.Concat(refusals.OrderBy(r => Array.IndexOf(order, r.Id)).Select(r => $"\n  {r.Id}: [{r.Error.Code}] {r.Error.Message}"))));

            ct.ThrowIfCancellationRequested();
            // Side by side: no two changes touch the same path.
            var prepared = changes.Select((c, i) => (c.Change, Bytes: ready[i].Value)).OrderBy(p => p.Change.Kind).ToList();
            var errors = await Bounded.ChangeAsync(prepared, "refactoring.write_failed", p => WriteAsync(p.Change, p.Bytes));
            // The workspace follows what is on the disk now, one file after another, also when another file failed.
            for (var i = 0; i < prepared.Count; i++)
            {
                var (change, bytes) = prepared[i];
                if (change.Kind == FileChangeKind.Rename && (errors[i] is null || IsMoved(change)))
                    workspace.NotifyFileRenamed(change.SourceAbsolutePath!, change.AbsolutePath);   // renames the document in place when it can
                if (errors[i] is null && (change.Kind != FileChangeKind.Rename || bytes.Length > 0)) workspace.NotifyFileWritten(change.AbsolutePath, change.NewText);
            }
            var written = prepared.Select(p => p.Change.RelativePath).ToList();
            if (Bounded.Failure(errors, written) is { } failure) return Result<AppliedRefactoring>.Fail(failure);

            foreach (var id in previewIds) store.Remove(id);
            return new AppliedRefactoring(string.Join(", ", previewIds), written);
        }
        finally { _applyLock.Release(); }
    }

    private static async Task<Error?> WriteAsync(FileChange change, byte[] bytes)
    {
        try
        {
            switch (change.Kind)
            {
                case FileChangeKind.Create:
                    await using (var fs = new FileStream(change.AbsolutePath, FileMode.CreateNew, FileAccess.Write))
                        await fs.WriteAsync(bytes, CancellationToken.None);
                    break;
                case FileChangeKind.Rename:
                    Directory.CreateDirectory(Path.GetDirectoryName(change.AbsolutePath)!);
                    File.Move(change.SourceAbsolutePath!, change.AbsolutePath, overwrite: false);
                    if (bytes.Length > 0) await File.WriteAllBytesAsync(change.AbsolutePath, bytes, CancellationToken.None);
                    break;
                default:
                    await File.WriteAllBytesAsync(change.AbsolutePath, bytes, CancellationToken.None);
                    break;
            }
            return null;
        }
        catch (Exception ex) when (change.Kind == FileChangeKind.Rename && IsMoved(change))
        {
            return Error.Of("refactoring.write_failed", $"{ex.Message} The file was already moved from '{change.SourceRelativePath}', but its new content is not complete.");
        }
    }

    private static bool IsMoved(FileChange rename) => !File.Exists(rename.SourceAbsolutePath) && File.Exists(rename.AbsolutePath);

    /// <summary>The bytes to write for a file that is still in the state of the preview; empty for a rename that keeps the content.</summary>
    private async Task<Result<byte[]>> PrepareAsync(FileChange file, CancellationToken ct)
    {
        static Result<byte[]> Fail(string code, string message) => Result<byte[]>.Fail(code, message);
        var resolved = root.Resolve(file.AbsolutePath);
        if (resolved.IsFailure) return Result<byte[]>.Fail(resolved.Error!);
        if (file.Kind != FileChangeKind.Modify && (File.Exists(file.AbsolutePath) || Directory.Exists(file.AbsolutePath)) && (file.Kind == FileChangeKind.Create || File.Exists(file.SourceAbsolutePath)))
            return Fail("refactoring.target_exists", $"Target '{file.RelativePath}' already exists; it is never overwritten.");
        if (file.Kind == FileChangeKind.Create) return TextEncoding.Encode(file.RelativePath, file.NewText, new System.Text.UTF8Encoding(false));

        var (source, name) = file.Kind == FileChangeKind.Rename ? (file.SourceAbsolutePath ?? "", file.SourceRelativePath) : (file.AbsolutePath, file.RelativePath);
        var src = root.Resolve(source);
        if (src.IsFailure) return Result<byte[]>.Fail(src.Error!);
        if (!File.Exists(source)) return Fail("refactoring.stale", $"File '{name}' no longer exists.");
        var current = await File.ReadAllBytesAsync(source, ct);
        if (PreviewFactory.Fingerprint(source, current).Hash != file.Fingerprint!.Hash)
            return Fail("refactoring.stale", $"File '{name}' changed after the preview; run the preview again.");
        var decoded = TextFormat.Decode(current);
        if (file.Kind == FileChangeKind.Rename && decoded.Text == file.NewText) return Array.Empty<byte>();
        if (TextEncoding.Decode(current) is null) return Fail("file.binary", $"'{name}' has an unknown encoding; rewriting it would damage it.");
        return TextEncoding.Encode(file.RelativePath, file.NewText, decoded.Encoding);
    }
}
