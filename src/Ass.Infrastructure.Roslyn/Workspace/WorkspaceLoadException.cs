using Ass.Domain.Common;

namespace Ass.Infrastructure.Roslyn.Workspace;

/// <summary>
/// Thrown by <see cref="IWorkspaceService.AcquireAsync"/> when the workspace cannot be loaded
/// (the port returns a lease, not a Result). Roslyn-based services convert it to a failed Result.
/// </summary>
public sealed class WorkspaceLoadException(Error error) : Exception(error.ToString())
{
    public Error Error { get; } = error;
}
