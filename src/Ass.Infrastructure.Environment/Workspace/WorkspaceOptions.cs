namespace Ass.Infrastructure.Environment;

/// <summary>Configuration of the workspace root that confines all file and shell access (SEC-1).</summary>
public sealed class WorkspaceOptions
{
    /// <summary>Directory the agent is confined to (usually the solution directory).</summary>
    public string RootPath { get; set; } = string.Empty;
}
