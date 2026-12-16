using Ass.Domain.Common;
using Microsoft.Build.Locator;

namespace Ass.Infrastructure.Roslyn.Workspace;

/// <summary>Registers an MSBuild/SDK instance exactly once per process (AR-3, MSBuildLocator).</summary>
internal static class MsBuildBootstrap
{
    private static readonly object Gate = new();
    private static Error? _failure;
    private static bool _done;

    public static void EnsureRegistered()
    {
        lock (Gate)
        {
            if (!_done)
            {
                _done = true;
                try
                {
                    if (!MSBuildLocator.IsRegistered)
                    {
                        MSBuildLocator.RegisterDefaults();
                    }
                }
                catch (InvalidOperationException ex)
                {
                    _failure = Error.Of("workspace.msbuild_missing",
                        "No .NET SDK / MSBuild instance was found. Install the .NET SDK (https://dot.net) and make sure `dotnet` is on PATH. " + ex.Message);
                }
            }
            if (_failure is not null)
            {
                throw new WorkspaceLoadException(_failure);
            }
        }
    }
}
