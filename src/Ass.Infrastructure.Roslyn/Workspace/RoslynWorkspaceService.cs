using System.Diagnostics;
using System.Runtime.CompilerServices;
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
/// (<see cref="BeginTurn"/>, <see cref="Invalidate"/>). Revalidation re-reads changed documents in place and reloads
/// only when a build input or the set of source files changed. The disk always wins: when in doubt, reload.
/// Swappable behind <see cref="IWorkspaceService"/> (AR-3g).
/// </summary>
internal sealed class RoslynWorkspaceService : IWorkspaceService, IDisposable
{
    private static readonly string[] BuildInputNames =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig", "global.json"];
    private static readonly string[] BuildInputExtensions = [".csproj", ".sln", ".slnx", ".props", ".targets", ".globalconfig"];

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

    public RoslynWorkspaceService(IWorkspaceRoot root, ILogger<RoslynWorkspaceService> log)
    {
        _root = root;
        _log = log;
    }

    /// <summary>Test hook: completes when the last prefetch finished.</summary>
    internal Task PrefetchTask { get { lock (_stateLock) { return _prefetch; } } }

    internal bool HasLoadedState { get { lock (_stateLock) { return _state is not null; } } }

    /// <summary>Test hooks: how many times MSBuild opened a solution/project, and how many documents revalidation re-read.</summary>
    internal int LoadCount;
    internal int RefreshedDocuments;
    /// <summary>Test hook: runs once MSBuild is about to open a solution/project.</summary>
    internal Action? LoadStarting;

    public async Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await EnsureLoadedAsync(scope, ct).ConfigureAwait(false);
            lock (_stateLock) { state.Leases++; }
            return new Lease(this, state);
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    public void Prefetch(WorkspaceScope scope)
    {
        lock (_stateLock)
        {
            if (!_prefetch.IsCompleted) { return; }
            _prefetch = Task.Run(async () =>
            {
                // Run again when something was invalidated while we were loading, so the next tool does not pay for it.
                do
                {
                    try
                    {
                        await using var lease = await AcquireAsync(scope, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log.LogDebug("Workspace prefetch failed: {Message}", ex.Message);
                        return;
                    }
                }
                while (Volatile.Read(ref _stale) == 1);
            });
        }
    }

    public void Invalidate() => Volatile.Write(ref _stale, 1);

    public void NotifyFileWritten(string absolutePath, string newText)
    {
        var full = Path.GetFullPath(absolutePath);
        if (IsBuildInput(full))
        {
            Invalidate();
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
        lock (_stateLock)
        {
            if (!TryRenameInPlace(from, to)) { Invalidate(); }
        }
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

    public void Dispose() => Unload();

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
            var reason = Revalidate(cur);
            if (reason is not null)
            {
                _log.LogInformation("Workspace reload needed ({Reason})", reason);
                lock (_stateLock) { Retire(cur); _state = null; }
                cur = null;
            }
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
            return await AddProjectAsync(cur, csproj, ct).ConfigureAwait(false);
        }
        return await LoadProjectAsync(csproj, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Compares the loaded state with the disk. Returns null when the state is usable (changed documents were re-read
    /// in place), otherwise the reason why a full reload is needed.
    /// </summary>
    private string? Revalidate(LoadedState state)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            lock (_stateLock) { state.WritesDuringCheck = new HashSet<string>(StringComparer.Ordinal); }
            var now = WorkspaceSnapshot.Capture(_root.RootPath);
            var reason = state.Snapshot.ReloadReason(now);
            if (reason is not null) { return reason; }

            foreach (var (path, stamp) in state.ExtraInputs)
            {
                var cur = FileStamp.Read(path, now.CapturedUtc);
                if (cur is null != stamp is null) { return $"build input {(cur is null ? "removed" : "added")}: {path}"; }
                if (cur is not null && !stamp!.Value.Unchanged(cur.Value, path)) { return $"build input changed: {path}"; }
            }

            var changed = new List<string>();
            foreach (var (path, stamp) in state.Snapshot.Sources)
            {
                if (!stamp.Unchanged(now.Sources[path], path)) { changed.Add(path); }
            }
            var others = new Dictionary<string, FileStamp?>(StringComparer.Ordinal);
            foreach (var (path, stamp) in state.OtherDocuments)
            {
                var cur = FileStamp.Read(path, now.CapturedUtc);
                // Listed by the project but never on disk (generated on build): still absent means nothing changed.
                if (cur is null && stamp is not null) { return $"source file removed: {path}"; }
                if (cur is not null && (stamp is null || !stamp.Value.Unchanged(cur.Value, path))) { changed.Add(path); }
                others[path] = cur;
            }
            // What our tools reported is normally what they wrote, but the disk has the last word here too.
            HashSet<string> unverified;
            lock (_stateLock) { unverified = [.. state.Unverified]; }
            foreach (var path in unverified)
            {
                if (!File.Exists(path)) { return $"source file removed: {path}"; }
                if (!changed.Contains(path)) { changed.Add(path); }
            }

            // Read outside the lock; only files that are documents of the loaded solution matter.
            var solution = state.Solution;
            var texts = new List<(string Path, SourceText Text)>();
            foreach (var path in changed)
            {
                if (solution.GetDocumentIdsWithFilePath(path).Length == 0) { continue; }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                texts.Add((path, SourceText.From(stream)));
            }

            var refreshed = 0;
            lock (_stateLock)
            {
                var written = state.WritesDuringCheck!;
                state.WritesDuringCheck = null;
                var sol = state.Solution;
                foreach (var (path, text) in texts)
                {
                    if (written.Contains(path)) { continue; } // our own, newer write is already in the solution
                    sol = ApplyDiskText(state, sol, path, text, ref refreshed);
                }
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
            Interlocked.Add(ref RefreshedDocuments, refreshed);
            _log.LogDebug("Workspace revalidated in {Ms} ms ({Changed} changed, {Refreshed} re-read)", sw.ElapsedMilliseconds, changed.Count, refreshed);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "disk check failed: " + ex.Message;
        }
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
        var state = NewState(WorkspaceScopeKind.Solution);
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

    private async Task<LoadedState> LoadProjectAsync(string csproj, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var state = NewState(WorkspaceScopeKind.Project);
        try
        {
            var project = await state.Workspace.OpenProjectAsync(csproj, cancellationToken: ct).ConfigureAwait(false);
            RegisterProjects(state, project.Solution);
            state.Solution = project.Solution;
            state.LoadedProjects.Add(csproj);
            CaptureExtras(state, project.Solution, [csproj], state.Snapshot.CapturedUtc);
        }
        catch (OperationCanceledException) { Abandon(state); throw; }
        catch (Exception ex)
        {
            Abandon(state);
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(csproj)}': {ex.Message} {state.FailureSummary()}");
        }
        _log.LogInformation("Opened project {Project} in {Ms} ms", csproj, sw.ElapsedMilliseconds);
        Publish(state, null);
        return state;
    }

    private async Task<LoadedState> AddProjectAsync(LoadedState state, string csproj, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        Interlocked.Increment(ref LoadCount);
        try
        {
            var project = await state.Workspace.OpenProjectAsync(csproj, cancellationToken: ct).ConfigureAwait(false);
            RegisterProjects(state, project.Solution);
            state.LoadedProjects.Add(csproj);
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
        catch (Exception ex)
        {
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(csproj)}': {ex.Message} {state.FailureSummary()}");
        }
    }

    private static void RegisterProjects(LoadedState state, Solution sol)
    {
        foreach (var p in sol.Projects) { if (p.FilePath is not null) { state.LoadedProjects.Add(p.FilePath); } }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private LoadedState NewState(WorkspaceScopeKind kind)
    {
        // Snapshot first: anything written while MSBuild is loading is then newer than the snapshot and gets noticed.
        var snapshot = WorkspaceSnapshot.Capture(_root.RootPath);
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
            var sol = state.Solution;
            foreach (var (path, text) in _writesDuringLoad) { sol = ApplyWrite(state, sol, path, SourceText.From(text)); }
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

    /// <summary>A write by one of our tools: new text for a known document, or a new .cs file for the nearest project.</summary>
    private static Solution ApplyWrite(LoadedState state, Solution sol, string path, SourceText text)
    {
        var ids = sol.GetDocumentIdsWithFilePath(path);
        if (ids.Length > 0)
        {
            foreach (var id in ids) { sol = sol.WithDocumentText(id, text); }
            state.Overlay[path] = text;
            return sol;
        }
        if (!IsCSharp(path)) { return sol; }
        var owner = sol.Projects
            .Where(p => p.FilePath is not null && path.StartsWith(Path.GetDirectoryName(p.FilePath)! + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(p => p.FilePath!.Length)
            .FirstOrDefault();
        if (owner is null) { return sol; }
        state.Overlay[path] = text;
        state.AddedDocuments[path] = owner.Id;
        return owner.AddDocument(Path.GetFileName(path), text, filePath: path).Project.Solution;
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
        if (state.AddedDocuments.TryGetValue(path, out var ownerId) && sol.GetProject(ownerId) is { } owner)
        {
            return owner.AddDocument(Path.GetFileName(path), text, filePath: path).Project.Solution;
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
            state.Overlay[path] = text;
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
        _gate.Release();
    }

    private sealed class LoadedState(MSBuildWorkspace workspace, WorkspaceScopeKind kind, WorkspaceSnapshot snapshot)
    {
        public MSBuildWorkspace Workspace { get; } = workspace;
        public WorkspaceScopeKind Kind { get; } = kind;
        public volatile Solution Solution = null!;
        public HashSet<string> LoadedProjects { get; } = new(StringComparer.Ordinal);
        /// <summary>Texts that differ from what the MSBuild workspace itself holds (our writes and re-read files).</summary>
        public Dictionary<string, SourceText> Overlay { get; } = new(StringComparer.Ordinal);
        /// <summary>Files our tools created after the load, with the project they were put into.</summary>
        public Dictionary<string, ProjectId> AddedDocuments { get; } = new(StringComparer.Ordinal);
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
