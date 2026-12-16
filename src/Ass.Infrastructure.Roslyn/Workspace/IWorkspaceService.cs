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
/// Access to a loaded Roslyn solution. Implementations: workspace-per-agent-turn (AR-3a), prefetch (AR-3d),
/// serialised access (AR-3e) and invalidation (AR-3f). Dispose the lease to release the access lock.
/// </summary>
public interface IWorkspaceService
{
    Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct);
    /// <summary>Starts loading in the background (AR-3d). Safe to call repeatedly.</summary>
    void Prefetch(WorkspaceScope scope);
    /// <summary>Marks the loaded state stale (after shell/git writes); next Acquire reloads as needed (AR-3f).</summary>
    void Invalidate();
    /// <summary>Applies an in-memory text change for a file written by our tools (AR-3f) without a reload.</summary>
    void NotifyFileWritten(string absolutePath, string newText);
    /// <summary>Called at the start of an agent turn: releases the previous turn's workspace.</summary>
    void BeginTurn();
}

public interface IWorkspaceLease : IAsyncDisposable
{
    Solution Solution { get; }
    Document? FindDocument(string absolutePath);
    Project? FindProject(string absolutePath);
}
