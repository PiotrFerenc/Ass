using Ass.Application.Abstractions;

namespace Ass.Infrastructure.Environment;

/// <summary>Hands the walk of glob and grep to other infrastructure projects, so there is one set of ignore rules.</summary>
internal sealed class WorkspaceFiles(IWorkspaceRoot root) : IWorkspaceFiles
{
    public IEnumerable<string> Enumerate(CancellationToken ct) => WorkspaceWalker.EnumerateFiles(root.RootPath, ct);
}
