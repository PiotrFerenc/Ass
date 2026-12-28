using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Roslyn.Workspace;

public enum WorkspaceScopeKind { Solution, Project }

/// <summary>What to load (AR-3b): whole solution or only the project containing a file.</summary>
public sealed record WorkspaceScope(WorkspaceScopeKind Kind, string? Path = null)
{
    public static WorkspaceScope WholeSolution { get; } = new(WorkspaceScopeKind.Solution);
    public static WorkspaceScope ProjectContaining(string filePath) => new(WorkspaceScopeKind.Project, filePath);
}

/// <summary>
/// Access to a loaded Roslyn solution. Implementations: one workspace kept across turns and revalidated against the
/// disk (AR-3a), prefetch (AR-3d), serialised access (AR-3e) and invalidation (AR-3f). Dispose the lease to release
/// the access lock.
/// </summary>
public interface IWorkspaceService
{
    Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct);
    /// <summary>
    /// A lease on the whole solution when it is loaded and nobody is using it, otherwise null. For work that is only worth doing when it
    /// is cheap: never starts a load and never waits for one or for another lease. The solution is checked against the disk like in
    /// <see cref="AcquireAsync"/>; when that says a reload is needed the answer is null too.
    /// </summary>
    Task<IWorkspaceLease?> TryAcquireLoadedAsync(CancellationToken ct) => Task.FromResult<IWorkspaceLease?>(null);
    /// <summary>Starts loading in the background (AR-3d). Safe to call repeatedly.</summary>
    void Prefetch(WorkspaceScope scope);
    /// <summary>
    /// Says that files may have changed behind the workspace's back (shell/git writes). The next Acquire or Prefetch
    /// checks the loaded state against the disk: changed documents are re-read in place, source files that appeared or
    /// disappeared are added or removed where the owning project is known for certain, and the workspace is reloaded
    /// only when a build input changed or that cannot be told (AR-3f).
    /// </summary>
    void Invalidate();
    /// <summary>Applies an in-memory text change for a file written by our tools (AR-3f) without a reload.</summary>
    void NotifyFileWritten(string absolutePath, string newText);
    /// <summary>
    /// A source file was renamed on disk by one of our tools (content unchanged). Implementations that can rename the
    /// document in place do so; the default falls back to <see cref="Invalidate"/>.
    /// </summary>
    void NotifyFileRenamed(string fromAbsolutePath, string toAbsolutePath) => Invalidate();
    /// <summary>
    /// Called at the start of an agent turn. The loaded workspace is kept; because the user may have edited files in
    /// the meantime it is revalidated against the disk before its next use (same check as <see cref="Invalidate"/>).
    /// </summary>
    void BeginTurn();
}

public interface IWorkspaceLease : IAsyncDisposable
{
    Solution Solution { get; }
    Document? FindDocument(string absolutePath);
    Project? FindProject(string absolutePath);
}
