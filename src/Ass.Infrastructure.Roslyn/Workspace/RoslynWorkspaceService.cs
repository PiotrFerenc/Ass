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
/// Workspace-per-turn strategy (AR-3a..AR-3f): lazy load, serialised leases, in-memory overlay of our own writes,
/// full reload when build inputs change. Swappable behind <see cref="IWorkspaceService"/> (AR-3g).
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
    private volatile bool _stale;
    private Task _prefetch = Task.CompletedTask;

    public RoslynWorkspaceService(IWorkspaceRoot root, ILogger<RoslynWorkspaceService> log)
    {
        _root = root;
        _log = log;
    }

    /// <summary>Test hook: completes when the last prefetch finished.</summary>
    internal Task PrefetchTask => _prefetch;

    internal bool HasLoadedState { get { lock (_stateLock) { return _state is not null; } } }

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
                try
                {
                    await using var lease = await AcquireAsync(scope, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogDebug("Workspace prefetch failed: {Message}", ex.Message);
                }
            });
        }
    }

    public void Invalidate() => _stale = true;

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
            if (_state is null) { return; }
            _state.Overlay[full] = newText;
            _state.Solution = ApplyText(_state.Solution, full, newText);
        }
    }

    public void BeginTurn()
    {
        lock (_stateLock)
        {
            Retire(_state);
            _state = null;
        }
    }

    public void Dispose() => BeginTurn();

    internal static bool IsBuildInput(string path)
    {
        var name = Path.GetFileName(path);
        return BuildInputNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || BuildInputExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    }

    private async Task<LoadedState> EnsureLoadedAsync(WorkspaceScope scope, CancellationToken ct)
    {
        MsBuildBootstrap.EnsureRegistered();
        LoadedState? cur;
        lock (_stateLock)
        {
            if (_stale)
            {
                _stale = false;
                Retire(_state);
                _state = null;
                _log.LogInformation("Workspace invalidated, reloading");
            }
            cur = _state;
        }

        if (scope.Kind == WorkspaceScopeKind.Solution)
        {
            if (cur is { Kind: WorkspaceScopeKind.Solution }) { return cur; }
            lock (_stateLock) { Retire(cur); _state = null; }
            return await LoadSolutionAsync(ct).ConfigureAwait(false);
        }

        var csproj = FindProjectFile(scope.Path);
        if (cur is not null)
        {
            if (cur.Kind == WorkspaceScopeKind.Solution || cur.LoadedProjects.Contains(csproj)) { return cur; }
            return await AddProjectAsync(cur, csproj, ct).ConfigureAwait(false);
        }
        return await LoadProjectAsync(csproj, ct).ConfigureAwait(false);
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

    private async Task<LoadedState> LoadSolutionAsync(CancellationToken ct)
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
            foreach (var p in sol.Projects) { if (p.FilePath is not null) { state.LoadedProjects.Add(p.FilePath); } }
            state.Solution = ApplyOverlay(sol, state.Overlay);
        }
        catch (OperationCanceledException) { state.Workspace.Dispose(); throw; }
        catch (WorkspaceLoadException) { state.Workspace.Dispose(); throw; }
        catch (Exception ex)
        {
            state.Workspace.Dispose();
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(candidates[0])}': {ex.Message} {state.FailureSummary()}");
        }
        _log.LogInformation("Opened solution {Sln} in {Ms} ms ({Failures} load warnings)", candidates[0], sw.ElapsedMilliseconds, state.Failures.Count);
        lock (_stateLock) { _state = state; }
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
            state.Solution = ApplyOverlay(project.Solution, state.Overlay);
            state.LoadedProjects.Add(csproj);
        }
        catch (OperationCanceledException) { state.Workspace.Dispose(); throw; }
        catch (Exception ex)
        {
            state.Workspace.Dispose();
            throw Fail("workspace.load_failed", $"Failed to open '{_root.ToRelative(csproj)}': {ex.Message} {state.FailureSummary()}");
        }
        _log.LogInformation("Opened project {Project} in {Ms} ms", csproj, sw.ElapsedMilliseconds);
        lock (_stateLock) { _state = state; }
        return state;
    }

    private async Task<LoadedState> AddProjectAsync(LoadedState state, string csproj, CancellationToken ct)
    {
        try
        {
            var project = await state.Workspace.OpenProjectAsync(csproj, cancellationToken: ct).ConfigureAwait(false);
            RegisterProjects(state, project.Solution);
            state.LoadedProjects.Add(csproj);
            lock (_stateLock) { state.Solution = ApplyOverlay(project.Solution, state.Overlay); }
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
        var ws = MSBuildWorkspace.Create();
        var state = new LoadedState(ws, kind);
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

    private static Solution ApplyOverlay(Solution sol, Dictionary<string, string> overlay)
    {
        foreach (var (path, text) in overlay) { sol = ApplyText(sol, path, text); }
        return sol;
    }

    private static Solution ApplyText(Solution sol, string path, string text)
    {
        var source = SourceText.From(text);
        var ids = sol.GetDocumentIdsWithFilePath(path);
        if (ids.Length > 0)
        {
            foreach (var id in ids) { sol = sol.WithDocumentText(id, source); }
            return sol;
        }
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) { return sol; }
        var owner = sol.Projects
            .Where(p => p.FilePath is not null && path.StartsWith(Path.GetDirectoryName(p.FilePath)! + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(p => p.FilePath!.Length)
            .FirstOrDefault();
        return owner is null ? sol : owner.AddDocument(Path.GetFileName(path), source, filePath: path).Project.Solution;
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

    private sealed class LoadedState(MSBuildWorkspace workspace, WorkspaceScopeKind kind)
    {
        public MSBuildWorkspace Workspace { get; } = workspace;
        public WorkspaceScopeKind Kind { get; } = kind;
        public volatile Solution Solution = null!;
        public HashSet<string> LoadedProjects { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Overlay { get; } = new(StringComparer.Ordinal);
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
