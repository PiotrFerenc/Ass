namespace Ass.Infrastructure.Roslyn.Workspace;

/// <summary>Tuning of the Roslyn workspace kept across turns (AR-3a).</summary>
public sealed class RoslynWorkspaceOptions
{
    /// <summary>
    /// The loaded solution and its compilations are dropped when the workspace has not been used for this long; the
    /// next use loads it again. Zero or negative keeps it for the whole session.
    /// </summary>
    public TimeSpan IdleUnloadAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>A check against the disk that takes longer than this is logged at Information level (Debug otherwise).</summary>
    public TimeSpan SlowRevalidation { get; set; } = TimeSpan.FromMilliseconds(500);
}
