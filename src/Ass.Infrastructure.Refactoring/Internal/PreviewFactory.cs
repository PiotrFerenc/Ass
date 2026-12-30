using System.Security.Cryptography;
using Ass.Application.Abstractions;
using Ass.Application.Common;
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

/// <summary>Helpers of operations that take a list.</summary>
internal static class Batch
{
    /// <summary>A single refusal keeps its own code; of several entries the error names every refused one, and none is applied.</summary>
    public static Error Refused(IReadOnlyList<(int Index, Error Error)> refusals, int count, string one = "entry", string many = "entries") => count == 1
        ? refusals[0].Error
        : Error.Of("refactoring.batch_refused", $"No preview was made; {refusals.Count} of {count} {many} are refused:"
            + string.Concat(refusals.Take(20).Select(r => $"\n  {one} {r.Index + 1}: [{r.Error.Code}] {r.Error.Message}"))
            + (refusals.Count > 20 ? $"\n  ... and {refusals.Count - 20} more" : ""));

    /// <summary>One project when all files belong to it (which also works without a solution file), otherwise the whole solution.</summary>
    public static WorkspaceScope ScopeFor(IWorkspaceRoot root, IEnumerable<string> paths)
    {
        var files = paths.Select(root.Resolve).Where(r => r.IsSuccess).Select(r => r.Value).Distinct(StringComparer.Ordinal).ToList();
        if (files.Count == 0) return WorkspaceScope.WholeSolution;
        var one = files.Count == 1 || (ProjectDirectory(root, files[0]) is { } first && files.TrueForAll(f => ProjectDirectory(root, f) == first));
        return one ? WorkspaceScope.ProjectContaining(files[0]) : WorkspaceScope.WholeSolution;
    }

    /// <summary>The nearest directory above the file that holds a project file, the way the workspace picks the project of a file.</summary>
    private static string? ProjectDirectory(IWorkspaceRoot root, string file)
    {
        for (var dir = Path.GetDirectoryName(file); dir is not null && root.Resolve(dir).IsSuccess; dir = Path.GetDirectoryName(dir))
            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.csproj").Any()) return dir;
        return null;
    }
}

internal sealed record PlannedEdit(string AbsolutePath, string NewText);
internal sealed record PlannedCreate(string AbsolutePath, string Text, string LineEnding);
/// <param name="NewText">New content of the renamed file; null when only the path changes.</param>
internal sealed record PlannedRename(string FromAbsolutePath, string ToAbsolutePath, string? NewText = null);

/// <summary>Result of a file-level refactoring: edits of existing files, new files, renames.</summary>
internal sealed record ChangePlan(IReadOnlyList<PlannedEdit> Edits, IReadOnlyList<PlannedCreate> Creates, IReadOnlyList<PlannedRename> Renames)
{
    /// <summary>Added to the description of the preview: something only the finished plan knows.</summary>
    public string? Note { get; init; }

    public static ChangePlan Of(IEnumerable<PlannedEdit>? edits = null, IEnumerable<PlannedCreate>? creates = null, IEnumerable<PlannedRename>? renames = null) =>
        new([.. edits ?? []], [.. creates ?? []], [.. renames ?? []]);
}

/// <summary>
/// Shared preview pipeline (FR-R5): runs an operation that produces a new Solution, converts it to diffs and
/// a pending change set with file fingerprints. Nothing is written to disk.
/// </summary>
internal sealed class PreviewFactory(IWorkspaceService workspace, IWorkspaceRoot root, IPreviewStore store)
{
    public async Task<Result<RefactoringPreview>> RunAsync(
        string description, WorkspaceScope scope,
        Func<OperationContext, Task<Result<Solution>>> operation, CancellationToken ct, Func<string>? note = null)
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
            if (note is not null) description += ". " + note();   // something only the finished operation knows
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
                    return Differs(abs, root.ToRelative(abs), disk);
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

    /// <summary>
    /// The workspace has another text than the disk. Roslyn loads files that are not UTF-8 with a code page of its own choice, and would do so
    /// again on every load, so it is given the text as it is decoded here; the next attempt then finds both equal.
    /// </summary>
    private Result<RefactoringPreview> Differs(string abs, string rel, DecodedFile disk)
    {
        if (disk.Encoding is not System.Text.UTF8Encoding) workspace.NotifyFileWritten(abs, disk.Text);
        return Result<RefactoringPreview>.Fail("refactoring.stale", $"File '{rel}' on disk differs from the loaded workspace; retry after the workspace reloads.");
    }

    /// <summary>
    /// Preview pipeline for operations that edit existing files, create new files and/or rename files (FR-R5).
    /// All paths are confined to the workspace root; created/rename targets must not exist yet.
    /// </summary>
    public async Task<Result<RefactoringPreview>> PlanAsync(
        string description, WorkspaceScope scope,
        Func<OperationContext, Task<Result<ChangePlan>>> operation, CancellationToken ct)
    {
        IWorkspaceLease lease;
        try { lease = await workspace.AcquireAsync(scope, ct); }
        catch (OperationCanceledException) { throw; }
        catch (WorkspaceLoadException ex) { return Result<RefactoringPreview>.Fail(ex.Error); }
        catch (Exception ex) { return Result<RefactoringPreview>.Fail("workspace.unavailable", ex.Message); }

        await using (lease)
        {
            Result<ChangePlan> plan;
            try { plan = await operation(new OperationContext(lease, root)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return Result<RefactoringPreview>.Fail("refactoring.failed", ex.Message); }
            if (plan.IsFailure) return Result<RefactoringPreview>.Fail(plan.Error!);
            try { return await BuildPlanAsync(description, lease, plan.Value, ct); }
            catch (IOException ex) { return Result<RefactoringPreview>.Fail("refactoring.failed", ex.Message); }
        }
    }

    private async Task<Result<RefactoringPreview>> BuildPlanAsync(string description, IWorkspaceLease lease, ChangePlan plan, CancellationToken ct)
    {
        if (plan.Note is not null) description += ". " + plan.Note;
        var files = new List<FileChange>();
        var diffs = new List<FileDiff>();
        var touched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var edit in plan.Edits)
        {
            var resolved = root.Resolve(edit.AbsolutePath);
            if (resolved.IsFailure) return Result<RefactoringPreview>.Fail(resolved.Error!);
            var abs = resolved.Value;
            if (!touched.Add(abs)) return Result<RefactoringPreview>.Fail("refactoring.failed", $"File '{root.ToRelative(abs)}' is touched twice by the refactoring.");
            if (!File.Exists(abs)) return Result<RefactoringPreview>.Fail("file.not_found", $"File '{root.ToRelative(abs)}' does not exist on disk.");
            var bytes = await File.ReadAllBytesAsync(abs, ct);
            var disk = TextFormat.Decode(bytes);
            var original = lease.FindDocument(abs);
            if (original is not null)
            {
                var wsText = (await original.GetTextAsync(ct)).ToString();
                if (TextFormat.NormalizeLineEndings(wsText, "\n") != TextFormat.NormalizeLineEndings(disk.Text, "\n"))
                    return Differs(abs, root.ToRelative(abs), disk);
            }
            var rel = root.ToRelative(abs);
            var newText = TextFormat.NormalizeLineEndings(edit.NewText, disk.LineEnding);
            if (newText == disk.Text) continue;
            var (diff, added, removed) = UnifiedDiff.Create(rel, disk.Text, newText);
            diffs.Add(new FileDiff(rel, diff, added, removed));
            files.Add(new FileChange(abs, rel, newText, Fingerprint(abs, bytes)));
        }

        foreach (var create in plan.Creates)
        {
            var resolved = root.Resolve(create.AbsolutePath);
            if (resolved.IsFailure) return Result<RefactoringPreview>.Fail(resolved.Error!);
            var abs = resolved.Value;
            var rel = root.ToRelative(abs);
            if (!touched.Add(abs)) return Result<RefactoringPreview>.Fail("refactoring.failed", $"File '{rel}' is touched twice by the refactoring.");
            if (File.Exists(abs) || Directory.Exists(abs))
                return Result<RefactoringPreview>.Fail("refactoring.target_exists", $"Target '{rel}' already exists; existing files are never overwritten.");
            var dir = Path.GetDirectoryName(abs);
            if (dir is null || !Directory.Exists(dir))
                return Result<RefactoringPreview>.Fail("refactoring.failed", $"Directory of '{rel}' does not exist.");
            var newText = TextFormat.NormalizeLineEndings(create.Text, create.LineEnding);
            var (diff, added, removed) = UnifiedDiff.Create(rel, null, newText);
            diffs.Add(new FileDiff(rel, "new file: " + rel + "\n" + diff, added, removed));
            files.Add(new FileChange(abs, rel, newText, null, FileChangeKind.Create));
        }

        foreach (var rename in plan.Renames)
        {
            var from = root.Resolve(rename.FromAbsolutePath);
            if (from.IsFailure) return Result<RefactoringPreview>.Fail(from.Error!);
            var to = root.Resolve(rename.ToAbsolutePath);
            if (to.IsFailure) return Result<RefactoringPreview>.Fail(to.Error!);
            var fromRel = root.ToRelative(from.Value);
            var toRel = root.ToRelative(to.Value);
            if (!File.Exists(from.Value)) return Result<RefactoringPreview>.Fail("file.not_found", $"File '{fromRel}' does not exist on disk.");
            if (File.Exists(to.Value) || Directory.Exists(to.Value))
                return Result<RefactoringPreview>.Fail("refactoring.target_exists", $"Target '{toRel}' already exists; existing files are never overwritten.");
            if (!touched.Add(from.Value) || !touched.Add(to.Value))
                return Result<RefactoringPreview>.Fail("refactoring.failed", $"File '{fromRel}' is touched twice by the refactoring.");
            var bytes = await File.ReadAllBytesAsync(from.Value, ct);
            var disk = TextFormat.Decode(bytes);
            var newText = disk.Text;
            var header = $"rename from {fromRel}\nrename to {toRel}\n";
            if (rename.NewText is null) diffs.Add(new FileDiff(toRel, header, 0, 0));
            else
            {
                if (lease.FindDocument(from.Value) is { } original
                    && TextFormat.NormalizeLineEndings((await original.GetTextAsync(ct)).ToString(), "\n") != TextFormat.NormalizeLineEndings(disk.Text, "\n"))
                    return Differs(from.Value, fromRel, disk);
                newText = TextFormat.NormalizeLineEndings(rename.NewText, disk.LineEnding);
                var (diff, added, removed) = UnifiedDiff.Create(toRel, disk.Text, newText);
                diffs.Add(new FileDiff(toRel, header + diff, added, removed));
            }
            files.Add(new FileChange(to.Value, toRel, newText, Fingerprint(from.Value, bytes), FileChangeKind.Rename, from.Value, fromRel));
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
