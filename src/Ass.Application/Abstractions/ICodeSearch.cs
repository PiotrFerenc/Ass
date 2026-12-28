using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>
/// Concept search over the C# declarations of the workspace. Works on syntax alone, so it answers before (and without) a loaded
/// solution; a solution that happens to be loaded only adds call sites and implementations to the best hits.
/// </summary>
public interface ICodeSearch
{
    Task<Result<CodeSearchResult>> SearchAsync(CodeSearchRequest request, CancellationToken ct);
}

/// <summary>Every file of the workspace as glob and grep see it: .gitignore honoured, bin/obj/.git left out, symlinks never followed.</summary>
public interface IWorkspaceFiles
{
    /// <summary>Workspace-relative paths with '/' separators, walked lazily and without the result cap of <see cref="IFileSystem.GlobAsync"/>.</summary>
    IEnumerable<string> Enumerate(CancellationToken ct);
}
