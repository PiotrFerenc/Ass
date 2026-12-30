using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// Copy, move and delete of whole files and directories. Moving and deleting act on the named entry itself: a symbolic link is moved or
/// removed, never what it points at. Directories holding a .git or .ass entry are refused, because no checkpoint covers them.
/// </summary>
internal sealed class PathOperationsService(WorkspaceRoot root) : IPathOperations
{
    private const int MaxSample = 20;
    private const int MaxListed = 500;
    private const int MaxRefusals = 20;

    private sealed record Plan(string Source, string? Destination, bool SourceIsLink, PathChange Change)
    {
        /// <summary>Files that are lost or moved, before asking whether a checkpoint holds them.</summary>
        public IReadOnlyList<string> AtRisk { get; init; } = [];
    }

    public Task<Result<PathChange>> PreviewAsync(PathOperation operation, CancellationToken ct) => Task.Run(() =>
    {
        var plan = Prepare(operation, ct);
        return plan.IsFailure ? Result<PathChange>.Fail(plan.Error!) : WithRisk(plan.Value, ct);
    }, ct);

    public Task<Result<PathChange>> ApplyAsync(PathOperation operation, CancellationToken ct) => Task.Run(() =>
    {
        var prepared = Prepare(operation, ct);
        if (prepared.IsFailure) return Result<PathChange>.Fail(prepared.Error!);
        var change = WithRisk(prepared.Value, ct);
        return Execute(operation, prepared.Value, ct) is { } error ? Result<PathChange>.Fail(error) : change;
    }, ct);

    public Task<Result<PathBatchChange>> PreviewBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct) => Task.Run(async () =>
    {
        var plans = await PrepareBatchAsync(operations, ct);
        return plans.IsFailure ? Result<PathBatchChange>.Fail(plans.Error!) : Summarize(plans.Value, ct);
    }, ct);

    public Task<Result<PathBatchChange>> ApplyBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct) => Task.Run(async () =>
    {
        var prepared = await PrepareBatchAsync(operations, ct);
        if (prepared.IsFailure) return Result<PathBatchChange>.Fail(prepared.Error!);
        var plans = prepared.Value;
        var summary = Summarize(plans, ct);
        ct.ThrowIfCancellationRequested();
        // Side by side: PrepareBatchAsync refuses entries that depend on each other.
        var errors = await Bounded.ChangeAsync(operations.Zip(plans).ToList(), "file.change_failed", e => Task.FromResult(Execute(e.First, e.Second, CancellationToken.None)));
        return Bounded.Failure(errors, plans.Select(p => p.Change.Source).ToList()) is { } failure ? Result<PathBatchChange>.Fail(failure) : Result<PathBatchChange>.Ok(summary);
    }, ct);

    /// <summary>Carries out a prepared operation; null when it succeeded.</summary>
    private static Error? Execute(PathOperation operation, Plan plan, CancellationToken ct)
    {
        try
        {
            switch (operation.Kind)
            {
                case PathOperationKind.Copy: Copy(plan, operation.Overwrite, ct); break;
                case PathOperationKind.Move: Move(plan, operation.Overwrite); break;
                case PathOperationKind.CreateDirectory: Directory.CreateDirectory(plan.Source); break;
                default: Delete(plan); break;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var partial = operation.Kind == PathOperationKind.Delete && plan.Change.IsDirectory ? " Part of the directory may already be deleted." : "";
            return Error.Of(operation.Kind == PathOperationKind.CreateDirectory ? "file.create_failed" : $"file.{operation.Kind.ToString().ToLowerInvariant()}_failed", ex.Message + partial);
        }
    }

    public Task<Result<DirectoryListing>> ListAsync(string? path, CancellationToken ct) => Task.Run(() =>
    {
        var resolved = root.Resolve(string.IsNullOrWhiteSpace(path) ? "." : path);
        if (resolved.IsFailure) return Result<DirectoryListing>.Fail(resolved.Error!);
        var rel = root.ToRelative(resolved.Value);
        if (File.Exists(resolved.Value)) return Result<DirectoryListing>.Fail("file.not_directory", $"'{rel}' is a file.");
        if (!Directory.Exists(resolved.Value)) return Result<DirectoryListing>.Fail("file.not_found", $"'{rel}' does not exist.");
        try
        {
            var ignored = WorkspaceWalker.IgnoreCheck(root.RootPath, rel == "." ? "" : rel);
            var all = new DirectoryInfo(resolved.Value).EnumerateFileSystemInfos()
                .OrderBy(e => IsRealDirectory(e) ? 0 : 1).ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
            var entries = new List<DirectoryEntry>();
            foreach (var e in all.Take(MaxListed))
            {
                ct.ThrowIfCancellationRequested();
                var isDirectory = IsRealDirectory(e);
                entries.Add(new DirectoryEntry(e.Name, isDirectory, e is FileInfo f && f.LinkTarget is null ? f.Length : null,
                    isDirectory && IsEmpty(e.FullName), ignored(e.Name, isDirectory), e.LinkTarget));
            }
            return Result<DirectoryListing>.Ok(new DirectoryListing(rel, entries, all.Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<DirectoryListing>.Fail("file.access_failed", ex.Message);
        }
    }, ct);

    private static bool IsEmpty(string directory)
    {
        try { return !Directory.EnumerateFileSystemEntries(directory).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- checks --------------------------------------------------------------------------

    private PathChange WithRisk(Plan plan, CancellationToken ct) => plan.Change with { NotInCheckpoint = CountIgnored(plan.AtRisk, ct) };

    /// <summary>The ignore rules are asked once for the whole batch, because every question walks a part of the workspace.</summary>
    private PathBatchChange Summarize(List<Plan> plans, CancellationToken ct) =>
        new(plans.Select(p => p.Change).ToList(), CountIgnored(plans.SelectMany(p => p.AtRisk).ToList(), ct));

    /// <summary>Checks all operations against the current state; one refusal refuses the batch, and the error names every refused entry.</summary>
    private async Task<Result<List<Plan>>> PrepareBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct)
    {
        var plans = new List<Plan>();
        var refusals = new List<Error>();
        foreach (var plan in await Bounded.ComputeAsync(operations, Bounded.Files, (o, token) => Task.FromResult(Prepare(o, token)), ct))
        {
            if (plan.IsFailure) refusals.Add(plan.Error!);
            else plans.Add(plan.Value);
        }
        if (refusals.Count == 0) refusals.AddRange(Overlaps(plans));
        if (refusals.Count == 0) return plans;
        var lines = refusals.Take(MaxRefusals).Select(e => $"\n  [{e.Code}] {e.Message}");
        var more = refusals.Count > MaxRefusals ? $"\n  ... and {refusals.Count - MaxRefusals} more" : "";
        return Result<List<Plan>>.Fail("path.batch_refused", $"Nothing was changed; {refusals.Count} problem(s) in {operations.Count} entries:{string.Concat(lines)}{more}");
    }

    /// <summary>
    /// Every operation was checked against the state before the batch, which only holds when no operation changes a path another one uses.
    /// Copying one source to several destinations is fine: a copy does not change its source.
    /// </summary>
    private IEnumerable<Error> Overlaps(List<Plan> plans)
    {
        for (var i = 0; i < plans.Count; i++)
        {
            for (var j = i + 1; j < plans.Count; j++)
            {
                if (Clash(plans[i], plans[j]) is { } clash)
                    yield return Error.Of("path.overlap", $"Entries {i + 1} and {j + 1} depend on each other: '{root.ToRelative(clash.A)}' and '{root.ToRelative(clash.B)}' are the same path or one contains the other.");
            }
        }
    }

    private (string A, string B)? Clash(Plan a, Plan b)
    {
        foreach (var (x, xChanges) in Uses(a))
            foreach (var (y, yChanges) in Uses(b))
                if ((xChanges || yChanges) && (root.IsSame(x, y) || root.IsUnder(x, y) || root.IsUnder(y, x))) return (x, y);
        return null;

        static IEnumerable<(string Path, bool Changes)> Uses(Plan p)
        {
            yield return (p.Source, p.Change.Kind != PathOperationKind.Copy);
            if (p.Destination is not null) yield return (p.Destination, true);
        }
    }

    /// <summary>All checks of one operation. The change is complete except for <see cref="PathChange.NotInCheckpoint"/>, see <see cref="WithRisk"/>.</summary>
    private Result<Plan> Prepare(PathOperation o, CancellationToken ct)
    {
        // A copy reads through links (and must stay inside the workspace); a move or deletion works on the entry itself.
        var source = o.Kind == PathOperationKind.Copy ? root.Resolve(o.Source) : root.ResolveEntryForWrite(o.Source);
        if (source.IsFailure) return Result<Plan>.Fail(source.Error!);
        var from = source.Value;
        var fromRel = root.ToRelative(from);
        try
        {
            var isLink = IsLink(from);
            var isDirectory = !isLink && Directory.Exists(from);
            if (o.Kind == PathOperationKind.CreateDirectory)
                return isLink || isDirectory || File.Exists(from)
                    ? Result<Plan>.Fail("file.exists", $"'{fromRel}' already exists.")
                    : new Plan(from, null, false, new PathChange(o.Kind, fromRel, null, true, 0, 0, false, 0, []));
            if (!isLink && !isDirectory && !File.Exists(from)) return Result<Plan>.Fail("file.not_found", $"'{fromRel}' does not exist.");

            string? to = null, toRel = null;
            var overwrites = false;
            if (o.Kind != PathOperationKind.Delete)
            {
                var destination = root.ResolveEntryForWrite(o.Destination!);
                if (destination.IsFailure) return Result<Plan>.Fail(destination.Error!);
                to = destination.Value;
                toRel = root.ToRelative(to);
                if (from == to) return Result<Plan>.Fail("path.same", "Source and destination are the same path.");
                if (isDirectory && root.IsUnder(to, from)) return Result<Plan>.Fail("path.inside_source", $"'{toRel}' lies inside '{fromRel}'.");
                // On a case-insensitive file system "a.cs" -> "A.cs" finds the source itself at the destination: a plain rename.
                var caseOnlyRename = o.Kind == PathOperationKind.Move && root.IsSame(from, to);
                if (!caseOnlyRename)
                {
                    if (IsLink(to)) return Result<Plan>.Fail("file.exists", $"'{toRel}' already exists (a symbolic link).");
                    if (Directory.Exists(to))
                        return Result<Plan>.Fail("file.exists", $"'{toRel}' is an existing directory. The destination must be the complete new path, e.g. '{toRel}/{Path.GetFileName(from)}'; directories are never merged or replaced.");
                    if (File.Exists(to))
                    {
                        if (isDirectory) return Result<Plan>.Fail("file.exists", $"'{toRel}' is an existing file; a directory cannot replace it.");
                        if (!o.Overwrite) return Result<Plan>.Fail("file.exists", $"'{toRel}' already exists; set overwrite to replace it.");
                        overwrites = true;
                    }
                }
            }

            var files = new List<string>();
            long bytes = 0;
            if (isDirectory)
            {
                var empty = true;
                foreach (var entry in Entries(new DirectoryInfo(from), ct))
                {
                    empty = false;
                    if (WorkspaceRoot.IsProtectedName(entry.Name))
                        return Result<Plan>.Fail("path.protected", $"'{fromRel}' contains '{root.ToRelative(entry.FullName)}'; directories with a '{entry.Name}' entry are not copied, moved or deleted.");
                    if (IsRealDirectory(entry)) continue;
                    files.Add(root.ToRelative(entry.FullName));
                    if (entry is not FileInfo file || file.LinkTarget is not null) continue;
                    if (o.Kind == PathOperationKind.Copy && TextFileReader.IsSpecial(file)) return NotRegular(file.FullName);
                    bytes += file.Length;
                }
                if (o.Kind == PathOperationKind.Delete && !empty && !o.Recursive)
                    return Result<Plan>.Fail("file.directory_not_empty", $"'{fromRel}' is not empty ({files.Count} files); set recursive to delete it with everything in it.");
                files.Sort(StringComparer.Ordinal);
            }
            else if (!isLink)
            {
                var file = new FileInfo(from);
                if (o.Kind == PathOperationKind.Copy && TextFileReader.IsSpecial(file)) return NotRegular(from);
                bytes = file.Length;
            }

            var atRisk = new List<string>();
            if (o.Kind != PathOperationKind.Copy && !isLink) atRisk.AddRange(isDirectory ? files.Where(f => !IsLink(Path.Combine(root.RootPath, f))) : [fromRel]);
            if (overwrites) atRisk.Add(toRel!);

            return new Plan(from, to, isLink, new PathChange(o.Kind, fromRel, toRel, isDirectory, isDirectory ? files.Count : 1, bytes, overwrites,
                0, files.Take(MaxSample).ToList())) { AtRisk = atRisk };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<Plan>.Fail("file.access_failed", ex.Message);
        }
    }

    /// <summary>Copying reads the content, which for a pipe would wait for a writer.</summary>
    private Result<Plan> NotRegular(string path) => Result<Plan>.Fail("file.not_regular", $"'{root.ToRelative(path)}' is a pipe, socket or device and cannot be copied.");

    /// <summary>How many of the files the ignore rules exclude (checkpoints hold tracked and untracked files, but not ignored ones).</summary>
    private int CountIgnored(IReadOnlyList<string> files, CancellationToken ct)
    {
        var left = files.ToHashSet(StringComparer.Ordinal);
        foreach (var top in files.Select(f => f.Split('/')).GroupBy(p => p.Length > 1 ? p[0] : null).ToList())
        {
            // Only the subtrees that hold the files are walked: their longest common directory.
            var prefix = top.First()[..^1];
            foreach (var parts in top)
            {
                var n = 0;
                while (n < prefix.Length && n < parts.Length - 1 && prefix[n] == parts[n]) n++;
                prefix = prefix[..n];
            }
            foreach (var rel in WorkspaceWalker.EnumerateFiles(root.RootPath, ct, directoryPrefix: prefix))
            {
                left.Remove(rel);
                if (left.Count == 0) return 0;
            }
        }
        return left.Count;
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static bool IsRealDirectory(FileSystemInfo entry) => entry is DirectoryInfo && entry.LinkTarget is null;

    /// <summary>Everything below a directory, parents first; symbolic links are returned but not entered.</summary>
    private static IEnumerable<FileSystemInfo> Entries(DirectoryInfo directory, CancellationToken ct)
    {
        var stack = new Stack<DirectoryInfo>([directory]);
        while (stack.TryPop(out var current))
        {
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                yield return entry;
                if (IsRealDirectory(entry)) stack.Push((DirectoryInfo)entry);
            }
        }
    }

    // ---- changes -------------------------------------------------------------------------

    private static void Copy(Plan plan, bool overwrite, CancellationToken ct)
    {
        var to = plan.Destination!;
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (!plan.Change.IsDirectory)
        {
            // Copied beside the target and renamed into place, so an interrupted copy never leaves half a file.
            var temp = Path.Combine(Path.GetDirectoryName(to)!, $".ass-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(plan.Source, temp);
                File.Move(temp, to, overwrite);
            }
            finally { File.Delete(temp); }
            return;
        }

        var entries = Entries(new DirectoryInfo(plan.Source), ct).ToList();
        Directory.CreateDirectory(to);
        try
        {
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(to, Path.GetRelativePath(plan.Source, entry.FullName));
                if (entry.LinkTarget is { } link)
                {
                    if (entry is DirectoryInfo) Directory.CreateSymbolicLink(target, link);
                    else File.CreateSymbolicLink(target, link);
                }
                else if (entry is DirectoryInfo) Directory.CreateDirectory(target);
                else File.Copy(entry.FullName, target);
            }
        }
        catch
        {
            // The destination did not exist before this call, so everything in it is ours.
            try { Directory.Delete(to, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void Move(Plan plan, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Destination!)!);
        // File.Move refuses a link to a directory; Directory.Move renames the link itself.
        if (Directory.Exists(plan.Source)) Directory.Move(plan.Source, plan.Destination!);
        else File.Move(plan.Source, plan.Destination!, overwrite);
    }

    private static void Delete(Plan plan)
    {
        if (plan.Change.IsDirectory) Directory.Delete(plan.Source, recursive: true);
        else if (plan.SourceIsLink && IsDirectoryEntry(plan.Source)) Directory.Delete(plan.Source);
        else File.Delete(plan.Source);
    }

    /// <summary>Windows keeps directory links and file links apart; elsewhere a link is always removed like a file.</summary>
    private static bool IsDirectoryEntry(string link) => OperatingSystem.IsWindows() && File.GetAttributes(link).HasFlag(FileAttributes.Directory);
}
