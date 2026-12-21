using Ass.Domain.Common;
using Microsoft.Build.Locator;

namespace Ass.Infrastructure.Roslyn.Workspace;

/// <summary>Registers an MSBuild/SDK instance exactly once per process (AR-3, MSBuildLocator).</summary>
internal static class MsBuildBootstrap
{
    private static readonly object Gate = new();
    private static Error? _failure;
    private static bool _done;

    /// <summary>What MSBuildLocator sets in our own process when it registers an SDK.</summary>
    internal static readonly string[] LocatorVariables = ["MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath"];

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
                        KeepingEnvironment(() => MSBuildLocator.RegisterDefaults());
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

    /// <summary>
    /// Runs the registration and puts the variables it set back to what they were.
    /// Every process started later (the user's "dotnet build", git hooks, ...) inherits our environment, and these variables would
    /// force the SDK chosen here on it, whatever its own global.json says. They are not needed after the registration: the assembly
    /// resolver stays in place, and MSBuildWorkspace evaluates projects in a separate build host that locates the SDK itself.
    /// </summary>
    internal static void KeepingEnvironment(Action register)
    {
        var before = LocatorVariables.Select(name => (name, value: Environment.GetEnvironmentVariable(name))).ToArray();
        try { register(); }
        finally
        {
            foreach (var (name, value) in before) { Environment.SetEnvironmentVariable(name, value); }
        }
    }
}
