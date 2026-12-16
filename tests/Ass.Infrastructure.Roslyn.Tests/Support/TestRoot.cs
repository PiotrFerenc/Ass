using Ass.Application.Abstractions;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Roslyn.Tests.Support;

internal sealed class TestRoot(string root) : IWorkspaceRoot
{
    public string RootPath { get; } = Path.GetFullPath(root);

    public Result<string> Resolve(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(RootPath, path));
        return full == RootPath || full.StartsWith(RootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : Result<string>.Fail("path.outside_root", $"'{path}' is outside the workspace root.");
    }

    public string ToRelative(string absolutePath) => Path.GetRelativePath(RootPath, absolutePath).Replace('\\', '/');
}
