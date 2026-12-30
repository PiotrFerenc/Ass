using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Common;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Workspace;

/// <summary>
/// Keeps one loaded workspace across turns (AR-3a..AR-3f): lazy load, serialised leases, in-place text updates for our
/// own writes, and a cheap revalidation against the disk whenever something may have changed behind our back
/// (<see cref="BeginTurn"/>, <see cref="Invalidate"/>). Revalidation re-reads changed documents in place, adds and
/// removes documents for source files that appeared or disappeared in projects that use the SDK's default globs, and
/// reloads when a build input changed or when it cannot tell which project a file belongs to. The disk always wins:
/// when in doubt, reload. A workspace that is not used for a while is dropped (<see cref="RoslynWorkspaceOptions"/>).
/// Swappable behind <see cref="IWorkspaceService"/> (AR-3g).
/// </summary>
internal sealed partial class RoslynWorkspaceService : IWorkspaceService, IDisposable
{
    private static readonly string[] BuildInputNames =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig", "global.json"];
    private static readonly string[] BuildInputExtensions = [".csproj", ".sln", ".slnx", ".props", ".targets", ".globalconfig", ".projitems"];
    /// <summary>Text in a project or imported file that can make the Compile items differ from the SDK's default globs.</summary>
    private static readonly string[] GlobMarkers = ["<Compile", "EnableDefaultCompileItems", "EnableDefaultItems", "DefaultItemExcludes"];

    private readonly IWorkspaceRoot _root;
    private readonly ILogger<RoslynWorkspaceService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private LoadedState? _state;
    private int _stale;
    private Task _prefetch = Task.CompletedTask;
    // Guarded by _stateLock: a load is running (under the gate), and the writes our tools reported meanwhile.
    private bool _loading;
    private readonly Dictionary<string, string> _writesDuringLoad = new(StringComparer.Ordinal);
    // Guarded by _stateLock.
    private bool _disposed;
    private WorkspaceScope? _lastScope;
    private Timer? _prefetchTimer;
    private readonly RoslynWorkspaceOptions _options;
    /// <summary>Cancels background loads on Dispose, so they do not finish into a workspace nobody owns.</summary>
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Timer? _idleTimer;
    private long _lastUsed = Stopwatch.GetTimestamp();

    public RoslynWorkspaceService(IWorkspaceRoot root, ILogger<RoslynWorkspaceService> log, RoslynWorkspaceOptions? options = null)
    {
        _root = root;
        _log = log;
        _options = options ?? new RoslynWorkspaceOptions();
        if (_options.IdleUnloadAfter > TimeSpan.Zero) { _idleTimer = new Timer(_ => UnloadIfIdle()); }
    }

    /// <summary>Test hook: completes when the last prefetch finished.</summary>
    internal Task PrefetchTask { get { lock (_stateLock) { return _prefetch; } } }

    internal bool HasLoadedState { get { lock (_stateLock) { return _state is not null; } } }

    /// <summary>Test hooks: how many times MSBuild opened a solution/project, and how many documents revalidation re-read.</summary>
    internal int LoadCount;
    internal int RefreshedDocuments;
    /// <summary>Test hooks: documents added to / removed from the loaded solution by revalidation, and idle unloads.</summary>
    internal int AddedDocumentCount;
    internal int RemovedDocumentCount;
    internal int IdleUnloads;
    /// <summary>
    /// How long to wait before refreshing in the background after the service itself asked for a check (a build input
    /// written by our tools, a rename it could not follow in place); further requests restart the wait.
    /// </summary>
    internal TimeSpan PrefetchDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    /// <summary>Test hook: runs inside revalidation, after the disk was walked and before anything is applied.</summary>
    internal Action? RevalidationWalked;
    /// <summary>Test hook: runs once MSBuild is about to open a solution/project.</summary>
    internal Action? LoadStarting;

    public async Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateLock) { ObjectDisposedException.ThrowIf(_disposed, this); }
            var state = await EnsureLoadedAsync(scope, ct).ConfigureAwait(false);
            lock (_stateLock)
            {
                state.Leases++;
                _lastScope = scope;
            }
            return new Lease(this, state);
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    public Task<IWorkspaceLease?> TryAcquireLoadedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_gate.Wait(0, CancellationToken.None)) { return Task.FromResult<IWorkspaceLease?>(null); } // in use, or loading
        var leased = false;
        try
        {
            LoadedState? cur;
            lock (_stateLock) { cur = _disposed ? null : _state; }
            if (cur is not { Kind: WorkspaceScopeKind.Solution }) { return Task.FromResult<IWorkspaceLease?>(null); }
            if (Interlocked.Exchange(ref _stale, 0) == 1 && DropIfOutdated(cur, ct)) { return Task.FromResult<IWorkspaceLease?>(null); }
            lock (_stateLock) { cur.Leases++; }
            leased = true;
            return Task.FromResult<IWorkspaceLease?>(new Lease(this, cur));
        }
        finally { if (!leased) { _gate.Release(); } }
    }

    public void Prefetch(WorkspaceScope scope)
    {
        lock (_stateLock)
        {
            if (_disposed || !_prefetch.IsCompleted) { return; }
            var ct = _disposeCts.Token;
            _prefetch = Task.Run(async () =>
            {
                // Run again when something was invalidated while we were loading, so the next tool does not pay for it.
                do
                {
                    try
                    {
                        await using var lease = await AcquireAsync(scope, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log.LogDebug("Workspace prefetch failed: {Message}", ex.Message);
                        return;
                    }
                }
                while (Volatile.Read(ref _stale) == 1 && !ct.IsCancellationRequested);
            });
        }
    }

    public void Invalidate() => Volatile.Write(ref _stale, 1);

    /// <summary>
    /// Asks for a check and starts it in the background after a short wait, so that a reload caused by our own tool
    /// runs while the model is thinking instead of blocking the next Roslyn tool. Nothing was ever loaded: nothing to do.
    /// </summary>
    private void InvalidateAndPrefetch()
    {
        Invalidate();
        WorkspaceScope? now = null;
        lock (_stateLock)
        {
            if (_disposed || _lastScope is null) { return; }
            if (PrefetchDelay <= TimeSpan.Zero) { now = _lastScope; }
            else
            {
                _prefetchTimer ??= new Timer(_ =>
                {
                    WorkspaceScope? scope;
                    lock (_stateLock) { scope = _disposed ? null : _lastScope; }
                    if (scope is not null) { Prefetch(scope); }
                });
                _prefetchTimer.Change(PrefetchDelay, Timeout.InfiniteTimeSpan);
            }
        }
        if (now is not null) { Prefetch(now); }
    }

    public void NotifyFileWritten(string absolutePath, string newText)
    {
        var full = Path.GetFullPath(absolutePath);
        if (IsBuildInput(full))
        {
            InvalidateAndPrefetch();
            return;
        }
        lock (_stateLock)
        {
            // A load in flight may already have read the old text: remember the write and apply it when the load finishes.
            if (_loading) { _writesDuringLoad[full] = newText; }
            if (_state is null) { return; }
            _state.WritesDuringCheck?.Add(full);
            var sol = ApplyWrite(_state, _state.Solution, full, SourceText.From(newText));
            _state.Solution = sol;
            // Only documents are checked against the disk later; the tools also report README edits and the like.
            if (sol.GetDocumentIdsWithFilePath(full).Length > 0) { _state.Unverified.Add(full); }
        }
    }

    public void NotifyFileRenamed(string fromAbsolutePath, string toAbsolutePath)
    {
        var from = Path.GetFullPath(fromAbsolutePath);
        var to = Path.GetFullPath(toAbsolutePath);
        bool renamed;
        lock (_stateLock) { renamed = TryRenameInPlace(from, to); }
        if (!renamed) { InvalidateAndPrefetch(); }
    }

    /// <summary>Renames the document in the loaded solution; false when only a reload can tell what the rename did.</summary>
    private bool TryRenameInPlace(string from, string to)
    {
        var state = _state;
        if (state is null) { return !_loading; } // nothing loaded: the next load reads the disk anyway
        if (_loading || state.WritesDuringCheck is not null) { return false; }
        if (IsBuildInput(from) || IsBuildInput(to) || !IsCSharp(from) || !IsCSharp(to)) { return false; }
        // Same directory only: default globs then keep the file in the same projects.
        if (!string.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to), StringComparison.Ordinal)) { return false; }

        var sol = state.Solution;
        var ids = sol.GetDocumentIdsWithFilePath(from);
        if (ids.Length == 0 || sol.GetDocumentIdsWithFilePath(to).Length > 0) { return false; }
        if (state.Snapshot.Sources.ContainsKey(to) || state.OtherDocuments.ContainsKey(to)) { return false; }

        var oldName = Path.GetFileName(from);
        foreach (var projectFile in ids.Select(id => sol.GetProject(id.ProjectId)?.FilePath).Distinct(StringComparer.Ordinal))
        {
            // A project that names the file explicitly (<Compile Include=...>) loses it on rename; only a reload knows.
            try
            {
                if (projectFile is null || File.ReadAllText(projectFile).Contains(oldName, StringComparison.OrdinalIgnoreCase)) { return false; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        var newName = Path.GetFileName(to);
        foreach (var id in ids) { sol = sol.WithDocumentFilePath(id, to).WithDocumentName(id, newName); }
        state.Solution = sol;
        // The MSBuild workspace still knows the file under its old name: opening one more project must start afresh.
        state.StructureChanged = true;
        if (state.Overlay.Remove(from, out var text)) { state.Overlay[to] = text; }
        if (state.AddedDocuments.Remove(from, out var owner)) { state.AddedDocuments[to] = owner; }
        if (state.Unverified.Remove(from)) { state.Unverified.Add(to); }
        // File.Move keeps the write time and length, so the stamp moves with the file.
        if (state.Snapshot.Sources.Remove(from, out var stamp)) { state.Snapshot.Sources[to] = stamp; }
        else if (state.OtherDocuments.Remove(from, out var other)) { state.OtherDocuments[to] = other; }
        else { return false; }
        return true;
    }

    /// <summary>
    /// Start of a turn: the user may have edited files since the last one, so the loaded state must be checked against
    /// the disk before it is used again. Nothing is discarded here; the check happens on the next Acquire/Prefetch.
    /// </summary>
    public void BeginTurn() => Invalidate();

    /// <summary>Drops the loaded workspace (tests, benchmark, shutdown).</summary>
    internal void Unload()
    {
        lock (_stateLock)
        {
            Retire(_state);
            _state = null;
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) { return; }
            _disposed = true;
            Retire(_state);
            _state = null;
            _prefetchTimer?.Dispose();
            _prefetchTimer = null;
        }
        _idleTimer?.Dispose();
        // A load still running is cancelled; if it finishes anyway, Publish disposes what it loaded.
        _disposeCts.Cancel();
    }

    /// <summary>
    /// Timer callback: drops the loaded state when nobody used it for <see cref="RoslynWorkspaceOptions.IdleUnloadAfter"/>.
    /// Loads, checks and leases all hold the gate, so taking it without waiting proves the workspace is not in use,
    /// and holding it while unloading keeps a new user out until the state is gone.
    /// </summary>
    private void UnloadIfIdle()
    {
        if (!_gate.Wait(0)) { return; } // in use: releasing the lease starts the wait again
        try
        {
            var remaining = _options.IdleUnloadAfter - Stopwatch.GetElapsedTime(Volatile.Read(ref _lastUsed));
            lock (_stateLock)
            {
                if (_disposed || _state is null) { return; }
                // Used again after this callback was queued: wait for the rest of the period.
                if (remaining > TimeSpan.Zero) { ArmIdleTimer(remaining); return; }
                Retire(_state);
                _state = null;
            }
            Interlocked.Increment(ref IdleUnloads);
            _log.LogInformation("Workspace unloaded after {Minutes:F0} min without use; the next use loads it again", _options.IdleUnloadAfter.TotalMinutes);
        }
        finally { _gate.Release(); }
    }

    private void ArmIdleTimer(TimeSpan due)
    {
        try { _idleTimer?.Change(due, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { /* disposed meanwhile: nothing left to unload */ }
    }

    internal static bool IsBuildInput(string path)
    {
        var name = Path.GetFileName(path);
        return BuildInputNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || BuildInputExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)
            || name.Equals(WorkspaceSnapshot.AssetsFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private async Task<LoadedState> EnsureLoadedAsync(WorkspaceScope scope, CancellationToken ct)
    {
        MsBuildBootstrap.EnsureRegistered();
        // Clear the flag before looking at the disk: an Invalidate() that arrives during the check is then not lost.
        var check = Interlocked.Exchange(ref _stale, 0) == 1;
        LoadedState? cur;
        lock (_stateLock) { cur = _state; }

        if (cur is not null && check)
        {
            if (DropIfOutdated(cur, ct)) { cur = null; }
        }

        if (scope.Kind == WorkspaceScopeKind.Solution)
        {
            if (cur is { Kind: WorkspaceScopeKind.Solution }) { return cur; }
            // A project-only state stays in place until the solution has actually loaded (repos without .sln/.slnx).
            return await LoadSolutionAsync(cur, ct).ConfigureAwait(false);
        }

        var csproj = FindProjectFile(scope.Path);
        if (cur is not null)
        {
            if (cur.Kind == WorkspaceScopeKind.Solution || cur.LoadedProjects.Contains(csproj)) { return cur; }
            // Documents were renamed, added or removed in memory since the load. The MSBuild workspace, which the next
            // OpenProject builds on, knows none of that, so open everything again from the disk instead.
            if (cur.StructureChanged) { return await LoadProjectsAsync([.. cur.RequestedProjects, csproj], cur, ct).ConfigureAwait(false); }
            return await AddProjectAsync(cur, csproj, ct).ConfigureAwait(false);
        }
        return await LoadProjectsAsync([csproj], null, ct).ConfigureAwait(false);
    }

    /// <summary>Checks the state against the disk and gives it up when only a reload can bring it up to date; true when it did.</summary>
    private bool DropIfOutdated(LoadedState state, CancellationToken ct)
    {
        string? reason;
        try { reason = Revalidate(state, ct); }
        catch
        {
            // Cancelled before anything was applied: the state is as it was and still has to be checked.
            Invalidate();
            throw;
        }
        if (reason is null) { return false; }
        _log.LogInformation("Workspace reload needed ({Reason})", reason);
        lock (_stateLock) { Retire(state); _state = null; }
        return true;
    }

    /// <summary>
    /// Compares the loaded state with the disk. Returns null when the state is usable (changed documents were re-read
    /// in place, appeared and disappeared files were added and removed), otherwise the reason why a full reload is
    /// needed. Throws only when cancelled, and then before anything was applied.
    /// </summary>
    private string? Revalidate(LoadedState state, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var stats = new CheckStats();
        string? reason = null;
        try
        {
            lock (_stateLock) { state.WritesDuringCheck = new HashSet<string>(StringComparer.Ordinal); }
            reason = CompareWithDisk(state, stats, ct);
            return reason;
        }
        catch (OperationCanceledException)
        {
            reason = "cancelled";
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return reason = "disk check failed: " + ex.Message;
        }
        catch (Exception ex)
        {
            // Not expected. The state may be half-compared, so do not trust it: load again from the disk.
            _log.LogWarning(ex, "Workspace revalidation failed unexpectedly; reloading");
            return reason = "disk check failed unexpectedly: " + ex.Message;
        }
        finally
        {
            // Always: a set left behind would look like a check in progress forever and block in-place renames.
            lock (_stateLock) { state.WritesDuringCheck = null; }
            _log.Log(sw.Elapsed > _options.SlowRevalidation ? LogLevel.Information : LogLevel.Debug,
                "Workspace revalidated in {Ms} ms: {Stamped} files stamped, {Changed} changed, {Refreshed} re-read, {Added} added, {Removed} removed, reload: {Reload}",
                sw.ElapsedMilliseconds, stats.Stamped, stats.Changed, stats.Refreshed, stats.Added, stats.Removed, reason ?? "no");
        }
    }

    private string? CompareWithDisk(LoadedState state, CheckStats stats, CancellationToken ct)
    {
        var now = WorkspaceSnapshot.Capture(_root.RootPath, ct);
        stats.Stamped = now.Sources.Count + now.Inputs.Count;
        RevalidationWalked?.Invoke();
        var reason = state.Snapshot.InputChange(now);
        if (reason is not null) { return reason; }

        foreach (var (path, stamp) in state.ExtraInputs)
        {
            ct.ThrowIfCancellationRequested();
            var cur = FileStamp.Read(path, now.CapturedUtc);
            if (cur is null != stamp is null) { return $"build input {(cur is null ? "removed" : "added")}: {path}"; }
            if (cur is not null && !stamp!.Value.Unchanged(cur.Value, path)) { return $"build input changed: {path}"; }
        }

        // Projects do not change during a check (loading holds the gate, as we do); documents may, through our tools.
        var solution = state.Solution;
        HashSet<string> unverified, addedByUs;
        lock (_stateLock)
        {
            unverified = [.. state.Unverified];
            addedByUs = [.. state.AddedDocuments.Keys];
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        var toRemove = new List<string>();
        var stillThere = 0;
        foreach (var (path, stamp) in state.Snapshot.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (now.Sources.TryGetValue(path, out var cur))
            {
                stillThere++;
                if (!stamp.Unchanged(cur, path)) { changed.Add(path); }
                continue;
            }
            // Gone from the disk. Not a document of a loaded project: nothing to do. A document: taking it out is what
            // a reload would do, as long as every project that has it lists its sources by the default globs.
            var ids = solution.GetDocumentIdsWithFilePath(path);
            if (ids.Length == 0) { continue; }
            if (!ids.All(id => solution.GetDocument(id) is not null && FollowsDefaultGlobs(state, solution, id.ProjectId, path)))
            {
                return $"source file removed: {path}";
            }
            toRemove.Add(path);
        }

        var toAdd = new List<(string Path, string ProjectFile)>();
        var accepted = new List<string>();
        if (now.Sources.Count != stillThere) // something appeared
        {
            foreach (var path in now.Sources.Keys)
            {
                if (state.Snapshot.Sources.ContainsKey(path)) { continue; }
                ct.ThrowIfCancellationRequested();
                var (kind, projectFile) = OwnerOfNewFile(state, solution, path);
                var docProjects = solution.GetDocumentIdsWithFilePath(path).Select(id => id.ProjectId).ToHashSet();
                switch (kind)
                {
                    case OwnerKind.Uncertain:
                        return $"source file added: {path}";
                    case OwnerKind.None:
                        // Under no loaded project (fixtures, samples, projects that are not loaded): not ours to add.
                        // A project that listed the file before it existed has it as a document; then it is new text.
                        if (docProjects.Count > 0) { changed.Add(path); }
                        break;
                    default:
                        if (docProjects.Count == 0) { toAdd.Add((path, projectFile!)); break; }
                        // Already there (created by our tool): fine when it sits where the globs put it.
                        if (!docProjects.SetEquals(ProjectsOf(solution, projectFile!))) { return $"source file added: {path}"; }
                        changed.Add(path);
                        accepted.Add(path);
                        break;
                }
            }
        }

        var others = new Dictionary<string, FileStamp?>(StringComparer.Ordinal);
        foreach (var (path, stamp) in state.OtherDocuments)
        {
            ct.ThrowIfCancellationRequested();
            if (now.Sources.ContainsKey(path)) { continue; } // appeared inside the walked tree: tracked there from now on
            var cur = FileStamp.Read(path, now.CapturedUtc);
            // Listed by the project but never on disk (generated on build): still absent means nothing changed.
            if (cur is null && stamp is not null) { return $"source file removed: {path}"; }
            if (cur is not null && (stamp is null || !stamp.Value.Unchanged(cur.Value, path))) { changed.Add(path); }
            others[path] = cur;
        }
        // What our tools reported is normally what they wrote, but the disk has the last word here too.
        foreach (var path in unverified)
        {
            if (File.Exists(path)) { changed.Add(path); continue; }
            if (state.Snapshot.Sources.ContainsKey(path)) { continue; } // handled above with the other removed files
            // Created by our tool after the last check and deleted again: we put the document in, so we take it out.
            if (addedByUs.Contains(path)) { toRemove.Add(path); continue; }
            return $"source file removed: {path}";
        }
        stats.Changed = changed.Count;

        // Read outside the lock; only files that are (or become) documents of the loaded solution matter.
        var texts = new List<(string Path, SourceText Text)>();
        foreach (var path in changed)
        {
            ct.ThrowIfCancellationRequested();
            if (solution.GetDocumentIdsWithFilePath(path).Length == 0) { continue; }
            texts.Add((path, ReadText(path)));
        }
        var additions = new List<(string Path, string ProjectFile, SourceText Text)>();
        foreach (var (path, projectFile) in toAdd)
        {
            ct.ThrowIfCancellationRequested();
            additions.Add((path, projectFile, ReadText(path)));
        }

        // From here on nothing is cancelled: the state changes in one step under the lock.
        var refreshed = 0;
        lock (_stateLock)
        {
            var written = state.WritesDuringCheck!;
            state.WritesDuringCheck = null;
            var sol = state.Solution;
            foreach (var path in toRemove)
            {
                if (written.Contains(path)) { continue; } // our tool wrote it again meanwhile: the next check decides
                foreach (var id in sol.GetDocumentIdsWithFilePath(path)) { sol = sol.RemoveDocument(id); }
                state.Overlay.Remove(path);
                state.AddedDocuments.Remove(path);
                stats.Removed++;
            }
            foreach (var (path, projectFile, text) in additions)
            {
                if (sol.GetDocumentIdsWithFilePath(path).Length > 0) { continue; } // our tool created it meanwhile
                foreach (var id in ProjectsOf(sol, projectFile)) { sol = AddDocument(sol, id, path, text); }
                stats.Added++;
            }
            foreach (var (path, text) in texts)
            {
                if (written.Contains(path)) { continue; } // our own, newer write is already in the solution
                sol = ApplyDiskText(state, sol, path, text, ref refreshed);
            }
            // Files our tools created are part of the disk snapshot now, like any other source file.
            foreach (var path in accepted) { state.AddedDocuments.Remove(path); }
            if (stats.Removed > 0 || stats.Added > 0 || accepted.Count > 0) { state.StructureChanged = true; }
            state.Solution = sol;
            state.Unverified.ExceptWith(unverified);
            foreach (var path in written)
            {
                state.Unverified.Add(path);
                // Written while we were looking: we cannot tell which version the new stamp describes, so read it again next time.
                if (now.Sources.ContainsKey(path)) { now.Sources[path] = FileStamp.Unknown; }
                else if (others.ContainsKey(path)) { others[path] = FileStamp.Unknown; }
            }
            if (written.Count > 0) { Invalidate(); }
            state.Snapshot = now;
            state.OtherDocuments = others;
        }
        stats.Refreshed = refreshed;
        Interlocked.Add(ref RefreshedDocuments, refreshed);
        Interlocked.Add(ref AddedDocumentCount, stats.Added);
        Interlocked.Add(ref RemovedDocumentCount, stats.Removed);
        return null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static SourceText ReadText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try { return SourceText.From(stream, StrictUtf8); }   // recognises byte order marks by itself
        catch (DecoderFallbackException)
        {
            stream.Position = 0;
            var bytes = new byte[stream.Length];
            stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return TextEncoding.Decode(bytes) is { } decoded ? SourceText.From(decoded.Text, decoded.Encoding) : SourceText.From(new MemoryStream(bytes));
        }
    }

    private enum OwnerKind { None, Certain, Uncertain }

    /// <summary>
    /// Which project a source file that appeared on disk belongs to. <see cref="OwnerKind.Certain"/> only when exactly
    /// one loaded project file has the path under its directory and that project takes its sources from the SDK's
    /// default globs; <see cref="OwnerKind.None"/> when the path is under no loaded project at all.
    /// </summary>
    private (OwnerKind Kind, string? ProjectFile) OwnerOfNewFile(LoadedState state, Solution solution, string path)
    {
        var facts = GlobFactsOf(state, solution);
        // Something outside the project files may add Compile items from anywhere: only MSBuild knows.
        if (facts.Doubt) { return (OwnerKind.Uncertain, null); }
        string? owner = null;
        foreach (var (dir, file) in facts.Projects)
        {
            if (!path.StartsWith(dir, StringComparison.Ordinal)) { continue; }
            if (owner is not null) { return (OwnerKind.Uncertain, null); } // nested projects or two in one directory
            owner = file;
        }
        if (owner is null) { return (OwnerKind.None, null); }
        return UsesDefaultGlobs(state, solution, facts, owner) ? (OwnerKind.Certain, owner) : (OwnerKind.Uncertain, null);
    }

    /// <summary>True when the project lists its sources by the default globs and <paramref name="path"/> is one of them by location.</summary>
    private bool FollowsDefaultGlobs(LoadedState state, Solution solution, ProjectId projectId, string path)
    {
        var file = solution.GetProject(projectId)?.FilePath;
        if (file is null) { return false; }
        var facts = GlobFactsOf(state, solution);
        if (facts.Doubt || !path.StartsWith(DirectoryPrefix(file), StringComparison.Ordinal)) { return false; }
        return UsesDefaultGlobs(state, solution, facts, file);
    }

    private GlobFacts GlobFactsOf(LoadedState state, Solution solution)
    {
        if (state.Globs is { } known) { return known; }
        var facts = new GlobFacts();
        foreach (var file in solution.Projects.Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null).Select(p => p.FilePath!).Distinct(StringComparer.Ordinal))
        {
            facts.Projects.Add((DirectoryPrefix(file), file));
            var text = TryReadAllText(file);
            var plain = text is not null && !GlobMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))
                // an explicit import (shared project, hand-written props under another name) can bring Compile items
                && !text.Contains("<Import", StringComparison.OrdinalIgnoreCase);
            facts.DefaultGlobs[file] = plain ? null : false;
            // A wildcard include that leaves the project directory can pick up files anywhere.
            if (text is null || FarReachingInclude().IsMatch(text)) { facts.Doubt = true; }
        }
        // Imported files inside the repo (Directory.Build.* and friends) apply to projects we cannot name cheaply.
        foreach (var input in state.Snapshot.Inputs.Keys.Concat(state.ExtraInputs.Keys))
        {
            var ext = Path.GetExtension(input);
            if (!ext.Equals(".props", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".targets", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".projitems", StringComparison.OrdinalIgnoreCase)) { continue; }
            if (!File.Exists(input)) { continue; }
            var text = TryReadAllText(input);
            if (text is null || GlobMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) { facts.Doubt = true; }
        }
        state.Globs = facts;
        return facts;
    }

    /// <summary>
    /// The project file shows nothing unusual, and what was loaded agrees: every source file under the project's
    /// directory is a document of every flavour (target framework) of the project. The second half catches whatever
    /// the text scan cannot see (items changed by a package's build files, for instance).
    /// </summary>
    private static bool UsesDefaultGlobs(LoadedState state, Solution solution, GlobFacts facts, string projectFile)
    {
        if (facts.DefaultGlobs.TryGetValue(projectFile, out var known) && known is { } answer) { return answer; }
        var dir = DirectoryPrefix(projectFile);
        var flavours = ProjectsOf(solution, projectFile);
        var result = flavours.Length > 0;
        foreach (var path in state.Snapshot.Sources.Keys)
        {
            if (!result) { break; }
            if (!path.StartsWith(dir, StringComparison.Ordinal)) { continue; }
            var ids = solution.GetDocumentIdsWithFilePath(path);
            foreach (var flavour in flavours)
            {
                if (!ids.Any(id => id.ProjectId == flavour)) { result = false; break; }
            }
        }
        facts.DefaultGlobs[projectFile] = result;
        return result;
    }

    [GeneratedRegex("""<Compile\s[^>]*Include\s*=\s*"[^"]*(\.\.|\$\()[^"]*\*""", RegexOptions.IgnoreCase)]
    private static partial Regex FarReachingInclude();

    private static string DirectoryPrefix(string projectFile) => Path.GetDirectoryName(projectFile)! + Path.DirectorySeparatorChar;

    private static string? TryReadAllText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>All projects loaded from one project file: one per target framework.</summary>
    private static ImmutableArray<ProjectId> ProjectsOf(Solution solution, string projectFile) =>
        [.. solution.Projects.Where(p => string.Equals(p.FilePath, projectFile, StringComparison.Ordinal)).Select(p => p.Id)];

    private static Solution AddDocument(Solution sol, ProjectId projectId, string path, SourceText text)
    {
        var project = sol.GetProject(projectId);
        if (project is null) { return sol; }
        // Same folders as MSBuild would give the document: the directories between the project and the file.
        var relative = project.FilePath is null ? null : Path.GetDirectoryName(Path.GetRelativePath(Path.GetDirectoryName(project.FilePath)!, path));
        var folders = string.IsNullOrEmpty(relative) || relative.StartsWith("..", StringComparison.Ordinal)
            ? null
            : relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return sol.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(path), text, folders, path);
    }

    private string FindProjectFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw Fail("workspace.no_project", "Project scope requires a file path.");
        }
        var resolved = _root.Resolve(path);
        if (resolved.IsFailure) { throw new WorkspaceLoadException(resolved.Error!); }
        var abs = resolved.Value;
        if (abs.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && File.Exists(abs)) { return abs; }

        var rootPath = Path.GetFullPath(_root.RootPath);
        var dir = Path.GetDirectoryName(abs);
        while (dir is not null)
        {
            var projects = Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, "*.csproj").OrderBy(p => p, StringComparer.Ordinal).ToList()
                : [];
            if (projects.Count > 0)
            {
                if (projects.Count > 1) { _log.LogInformation("Several projects in {Dir}; using {Project}", dir, projects[0]); }
                return projects[0];
            }
            if (string.Equals(Path.GetFullPath(dir), rootPath, StringComparison.Ordinal)) { break; }
            dir = Path.GetDirectoryName(dir);
        }
        throw Fail("workspace.no_project", $"No .csproj found for '{_root.ToRelative(abs)}'.");
    }

    private async Task<LoadedState> LoadSolutionAsync(LoadedState? replaced, CancellationToken ct)
    {
        var candidates = SolutionDiscovery.Find(_root.RootPath);
        if (candidates.Count == 0)
        {
            throw Fail("workspace.no_solution", "No .sln/.slnx file found under the workspace root.");
        }
        if (candidates.Count > 1)
        {
            _log.LogInformation("Found {Count} solution files; using {Chosen}", candidates.Count, candidates[0]);
        }
        var sw = Stopwatch.StartNew();
        var state = NewState(WorkspaceScopeKind.Solution, ct);
        try
        {
            var sol = await state.Workspace.OpenSolutionAsync(candidates[0], cancellationToken: ct).ConfigureAwait(false);
            if (!sol.Projects.Any()) { throw Fail("workspace.empty", "Solution loaded with no projects. " + state.FailureSummary()); }
            RegisterProjects(state, sol);
            state.Solution = sol;
            CaptureExtras(state, sol, [candidates[0]], state.Snapshot.CapturedUtc);
        }
        catch (OperationCanceledException) { Abandon(state); throw; }
        catch (WorkspaceLoadException) { Abandon(state); throw; }
        catch (Exception ex)
        {
            Abandon(state);
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(candidates[0])}': {ex.Message} {state.FailureSummary()}");
        }
        _log.LogInformation("Opened solution {Sln} in {Ms} ms ({Failures} load warnings)", candidates[0], sw.ElapsedMilliseconds, state.Failures.Count);
        Publish(state, replaced);
        return state;
    }

    /// <summary>Opens the given projects (and what they reference) in a fresh workspace: a project-only state.</summary>
    private async Task<LoadedState> LoadProjectsAsync(IReadOnlyList<string> csprojs, LoadedState? replaced, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var state = NewState(WorkspaceScopeKind.Project, ct);
        var current = csprojs[^1];
        try
        {
            foreach (var csproj in csprojs)
            {
                current = csproj;
                // Already there as a reference of an earlier one; asked for before but deleted since: nothing to open.
                var loaded = state.Workspace.CurrentSolution.Projects.Any(p => string.Equals(p.FilePath, csproj, StringComparison.Ordinal));
                if (!loaded && File.Exists(csproj))
                {
                    await state.Workspace.OpenProjectAsync(csproj, cancellationToken: ct).ConfigureAwait(false);
                    EnsureEvaluated(state, state.Workspace.CurrentSolution, csproj);
                }
                if (!state.RequestedProjects.Contains(csproj)) { state.RequestedProjects.Add(csproj); }
                state.LoadedProjects.Add(csproj);
            }
            var sol = state.Workspace.CurrentSolution;
            RegisterProjects(state, sol);
            state.Solution = sol;
            CaptureExtras(state, sol, csprojs, state.Snapshot.CapturedUtc);
        }
        catch (OperationCanceledException) { Abandon(state); throw; }
        catch (WorkspaceLoadException) { Abandon(state); throw; }
        catch (Exception ex)
        {
            Abandon(state);
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(current)}': {ex.Message} {state.FailureSummary()}");
        }
        _log.LogInformation("Opened {Count} project(s), last {Project}, in {Ms} ms", csprojs.Count, csprojs[^1], sw.ElapsedMilliseconds);
        Publish(state, replaced);
        return state;
    }

    private async Task<LoadedState> AddProjectAsync(LoadedState state, string csproj, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        Interlocked.Increment(ref LoadCount);
        try
        {
            var project = await state.Workspace.OpenProjectAsync(csproj, cancellationToken: ct).ConfigureAwait(false);
            EnsureEvaluated(state, project.Solution, csproj);
            RegisterProjects(state, project.Solution);
            state.LoadedProjects.Add(csproj);
            state.RequestedProjects.Add(csproj);
            state.Globs = null; // more projects: who owns which directory has to be worked out again
            lock (_stateLock)
            {
                // The workspace's own solution does not know our in-memory edits: put them back, each added document
                // into the project that owned it before, so loading one more project never moves a file elsewhere.
                var sol = project.Solution;
                foreach (var (path, text) in state.Overlay) { sol = Reapply(state, sol, path, text); }
                state.Solution = sol;
                CaptureExtras(state, sol, [csproj], started);
            }
            return state;
        }
        catch (OperationCanceledException) { throw; }
        catch (WorkspaceLoadException) { throw; }
        catch (Exception ex)
        {
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(csproj)}': {ex.Message} {state.FailureSummary()}");
        }
    }

    /// <summary>
    /// MSBuildWorkspace does not throw for a project file it cannot evaluate (broken XML, a failing import): it reports a failure and
    /// hands back a project without documents. Left like that, every tool would answer "file is not part of the workspace" for the
    /// project's own files and the real reason would only be in the log. A project that was asked for by path is therefore refused
    /// when it comes back empty and a load failure names it.
    /// </summary>
    private void EnsureEvaluated(LoadedState state, Solution solution, string csproj)
    {
        var project = solution.Projects.FirstOrDefault(p => string.Equals(p.FilePath, csproj, StringComparison.Ordinal));
        if (project is null || project.DocumentIds.Count > 0) { return; }
        var file = Path.GetFileName(csproj);
        bool named;
        lock (state.Failures) { named = state.Failures.Any(f => f.Contains(file, StringComparison.OrdinalIgnoreCase)); }
        if (named) { throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(csproj)}': the project file could not be evaluated. {state.FailureSummary()}"); }
    }

    private static void RegisterProjects(LoadedState state, Solution sol)
    {
        foreach (var p in sol.Projects) { if (p.FilePath is not null) { state.LoadedProjects.Add(p.FilePath); } }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private LoadedState NewState(WorkspaceScopeKind kind, CancellationToken ct)
    {
        // Snapshot first: anything written while MSBuild is loading is then newer than the snapshot and gets noticed.
        var snapshot = WorkspaceSnapshot.Capture(_root.RootPath, ct);
        lock (_stateLock)
        {
            _loading = true;
            _writesDuringLoad.Clear();
        }
        Interlocked.Increment(ref LoadCount);
        LoadStarting?.Invoke();
        var ws = MSBuildWorkspace.Create();
        var state = new LoadedState(ws, kind, snapshot);
        state.FailureHandler = ws.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                lock (state.Failures) { if (state.Failures.Count < 20) { state.Failures.Add(e.Diagnostic.Message); } }
                _log.LogWarning("Workspace load failure: {Message}", e.Diagnostic.Message);
            }
        });
        return state;
    }

    /// <summary>Makes a freshly loaded state current, applying the writes reported while it was loading.</summary>
    private void Publish(LoadedState state, LoadedState? replaced)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                // Disposed while loading: nobody would ever dispose this workspace, so do it here.
                _writesDuringLoad.Clear();
                _loading = false;
                state.DisposeWorkspace();
                throw new ObjectDisposedException(nameof(RoslynWorkspaceService));
            }
            var sol = state.Solution;
            foreach (var (path, text) in _writesDuringLoad)
            {
                sol = ApplyWrite(state, sol, path, SourceText.From(text));
                if (sol.GetDocumentIdsWithFilePath(path).Length > 0) { state.Unverified.Add(path); }
            }
            state.Solution = sol;
            _writesDuringLoad.Clear();
            _loading = false;
            if (!ReferenceEquals(replaced, state)) { Retire(replaced); }
            _state = state;
        }
    }

    private void Abandon(LoadedState state)
    {
        lock (_stateLock)
        {
            _writesDuringLoad.Clear();
            _loading = false;
        }
        state.DisposeWorkspace();
    }

    /// <summary>
    /// Records what the root walk cannot see: project and solution files outside it, restore output in non-default
    /// locations (present or not), and documents outside the walked tree (generated files in obj, linked files).
    /// </summary>
    private static void CaptureExtras(LoadedState state, Solution sol, IEnumerable<string> loadedFiles, DateTime loadStartedUtc)
    {
        var now = DateTime.UtcNow;
        var inputs = new HashSet<string>(loadedFiles, StringComparer.Ordinal);
        foreach (var p in sol.Projects)
        {
            if (p.FilePath is null) { continue; }
            inputs.Add(p.FilePath);
            var projectDir = Path.GetDirectoryName(p.FilePath);
            if (projectDir is not null) { inputs.Add(Path.Combine(projectDir, "obj", WorkspaceSnapshot.AssetsFileName)); }
            // obj/Debug/net10.0/X.dll, or artifacts/obj/X/debug/X.dll: the assets file sits one to three levels up.
            var dir = Path.GetDirectoryName(p.CompilationOutputInfo.AssemblyPath);
            for (var i = 0; i < 3 && !string.IsNullOrEmpty(dir); i++, dir = Path.GetDirectoryName(dir))
            {
                inputs.Add(Path.Combine(dir, WorkspaceSnapshot.AssetsFileName));
            }
        }
        foreach (var path in inputs)
        {
            if (state.Snapshot.Inputs.ContainsKey(path) || state.ExtraInputs.ContainsKey(path)) { continue; }
            state.ExtraInputs[path] = AfterLoad(FileStamp.Read(path, now), loadStartedUtc);
        }
        foreach (var doc in sol.Projects.SelectMany(p => p.Documents))
        {
            var path = doc.FilePath;
            if (path is null || state.Snapshot.Sources.ContainsKey(path) || state.OtherDocuments.ContainsKey(path)) { continue; }
            if (state.AddedDocuments.ContainsKey(path)) { continue; }
            // Text is loaded lazily. Not loaded yet: whatever is read later is at least as new as this stamp, so the
            // stamp can be trusted. Already loaded: a file written during the load is read again at the next check.
            var stamp = FileStamp.Read(path, now);
            state.OtherDocuments[path] = doc.TryGetText(out _) ? AfterLoad(stamp, loadStartedUtc) : stamp;
        }
    }

    /// <summary>
    /// A stamp taken after the load cannot vouch for a file written while the load was running (we do not know which
    /// version MSBuild saw), so such a file is marked unknown and counts as changed at the next check.
    /// </summary>
    private static FileStamp? AfterLoad(FileStamp? stamp, DateTime loadStartedUtc) =>
        stamp is { } s && s.Ticks >= (loadStartedUtc - FileStamp.RacyWindow).Ticks ? FileStamp.Unknown : stamp;

    /// <summary>
    /// A write by one of our tools: new text for a known document, or a new .cs file for the nearest project (every
    /// target framework of it). Whether that guess was right is decided at the next check against the disk.
    /// </summary>
    private static Solution ApplyWrite(LoadedState state, Solution sol, string path, SourceText text)
    {
        var ids = sol.GetDocumentIdsWithFilePath(path);
        if (ids.Length > 0)
        {
            foreach (var id in ids) { sol = sol.WithDocumentText(id, text); }
            state.Remember(path, text);
            return sol;
        }
        if (!IsCSharp(path)) { return sol; }
        var owner = sol.Projects
            .Where(p => p.FilePath is not null && path.StartsWith(DirectoryPrefix(p.FilePath), StringComparison.Ordinal))
            .OrderByDescending(p => p.FilePath!.Length)
            .FirstOrDefault();
        if (owner is null) { return sol; }
        var owners = ProjectsOf(sol, owner.FilePath!);
        state.Remember(path, text);
        state.AddedDocuments[path] = owners;
        foreach (var id in owners) { sol = AddDocument(sol, id, path, text); }
        return sol;
    }

    /// <summary>Puts an in-memory edit back after the workspace produced a new solution (one more project was opened).</summary>
    private static Solution Reapply(LoadedState state, Solution sol, string path, SourceText text)
    {
        var ids = sol.GetDocumentIdsWithFilePath(path);
        if (ids.Length > 0)
        {
            foreach (var id in ids) { sol = sol.WithDocumentText(id, text); }
            return sol;
        }
        if (state.AddedDocuments.TryGetValue(path, out var owners))
        {
            foreach (var id in owners) { sol = AddDocument(sol, id, path, text); }
        }
        return sol;
    }

    /// <summary>Text read from disk during revalidation; skipped when the document already has exactly that content.</summary>
    private static Solution ApplyDiskText(LoadedState state, Solution sol, string path, SourceText text, ref int refreshed)
    {
        var applied = false;
        foreach (var id in sol.GetDocumentIdsWithFilePath(path))
        {
            if (sol.GetDocument(id) is { } doc && doc.TryGetText(out var current) && current.ContentEquals(text)) { continue; }
            sol = sol.WithDocumentText(id, text);
            applied = true;
        }
        if (applied)
        {
            state.Remember(path, text);
            refreshed++;
        }
        return sol;
    }

    private static WorkspaceLoadException Fail(string code, string message) => new(Error.Of(code, message));

    private static void Retire(LoadedState? state)
    {
        if (state is null) { return; }
        state.Retired = true;
        if (state.Leases == 0) { state.DisposeWorkspace(); }
    }

    private void ReleaseLease(LoadedState state)
    {
        lock (_stateLock)
        {
            state.Leases--;
            if (state.Retired && state.Leases == 0) { state.DisposeWorkspace(); }
        }
        Volatile.Write(ref _lastUsed, Stopwatch.GetTimestamp());
        _gate.Release();
        if (_options.IdleUnloadAfter > TimeSpan.Zero) { ArmIdleTimer(_options.IdleUnloadAfter); }
    }

    private sealed class LoadedState(MSBuildWorkspace workspace, WorkspaceScopeKind kind, WorkspaceSnapshot snapshot)
    {
        public MSBuildWorkspace Workspace { get; } = workspace;
        public WorkspaceScopeKind Kind { get; } = kind;
        public volatile Solution Solution = null!;
        public HashSet<string> LoadedProjects { get; } = new(StringComparer.Ordinal);
        /// <summary>Project files opened on request, in order (project-only state); references come along by themselves.</summary>
        public List<string> RequestedProjects { get; } = [];
        /// <summary>
        /// Texts that differ from what the MSBuild workspace itself holds (our writes and re-read files). Only read
        /// when one more project is opened into a project-only state, so a solution state never fills it.
        /// </summary>
        public Dictionary<string, SourceText> Overlay { get; } = new(StringComparer.Ordinal);
        /// <summary>Files our tools created since the last check, with the projects (one per target framework) they were put into.</summary>
        public Dictionary<string, ImmutableArray<ProjectId>> AddedDocuments { get; } = new(StringComparer.Ordinal);
        /// <summary>
        /// Documents were renamed, added or removed in memory in a way the MSBuild workspace does not know and
        /// <see cref="Overlay"/> cannot replay: opening one more project then has to start from the disk.
        /// </summary>
        public bool StructureChanged { get; set; }
        /// <summary>What is known about how the loaded projects list their sources; worked out on first need.</summary>
        public GlobFacts? Globs { get; set; }
        /// <summary>The disk as it was when the state was loaded or last revalidated.</summary>
        public WorkspaceSnapshot Snapshot { get; set; } = snapshot;
        /// <summary>Build inputs outside the snapshot's walk; null means the file did not exist.</summary>
        public Dictionary<string, FileStamp?> ExtraInputs { get; } = new(StringComparer.Ordinal);
        /// <summary>Documents outside the snapshot's walk; null means the file did not exist.</summary>
        public Dictionary<string, FileStamp?> OtherDocuments { get; set; } = new(StringComparer.Ordinal);
        /// <summary>Non-null while a revalidation is reading the disk: paths our tools wrote meanwhile.</summary>
        public HashSet<string>? WritesDuringCheck { get; set; }
        /// <summary>Paths our tools reported as written since the last check against the disk.</summary>
        public HashSet<string> Unverified { get; } = new(StringComparer.Ordinal);
        public List<string> Failures { get; } = [];
        public IDisposable? FailureHandler { get; set; }
        public int Leases;
        public bool Retired;

        public void Remember(string path, SourceText text)
        {
            if (Kind == WorkspaceScopeKind.Project) { Overlay[path] = text; }
        }

        public string FailureSummary()
        {
            lock (Failures) { return Failures.Count == 0 ? "" : "Details: " + string.Join(" | ", Failures.Take(5)); }
        }

        public void DisposeWorkspace()
        {
            FailureHandler?.Dispose();
            Workspace.Dispose();
        }
    }

    private sealed class CheckStats
    {
        public int Stamped, Changed, Refreshed, Added, Removed;
    }

    private sealed class GlobFacts
    {
        /// <summary>Loaded C# project files with their directory (ending in a separator).</summary>
        public List<(string Dir, string File)> Projects { get; } = [];
        /// <summary>Per project file: false = not the default globs, null = the text looks plain but the documents were not compared yet.</summary>
        public Dictionary<string, bool?> DefaultGlobs { get; } = new(StringComparer.Ordinal);
        /// <summary>Some file may add or remove Compile items in a way we cannot attribute to one project.</summary>
        public bool Doubt { get; set; }
    }

    private sealed class Lease(RoslynWorkspaceService owner, LoadedState state) : IWorkspaceLease
    {
        private int _disposed;
        public Solution Solution => state.Solution;

        public Document? FindDocument(string absolutePath)
        {
            var ids = Solution.GetDocumentIdsWithFilePath(Path.GetFullPath(absolutePath));
            return ids.Length == 0 ? null : Solution.GetDocument(ids[0]);
        }

        public Project? FindProject(string absolutePath)
        {
            var full = Path.GetFullPath(absolutePath);
            return Solution.Projects.FirstOrDefault(p => string.Equals(p.FilePath, full, StringComparison.Ordinal))
                ?? FindDocument(full)?.Project;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) { owner.ReleaseLease(state); }
            return ValueTask.CompletedTask;
        }
    }
}
