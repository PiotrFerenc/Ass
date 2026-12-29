namespace Ass.Agent.Tools;

/// <summary>
/// The services of a second workspace: everything the agent tools need, rooted in another directory. Disposing releases them (loaded
/// solution, processes). It must not share state that belongs to one workspace with the main one, checkpoints above all.
/// </summary>
public interface IEditWorkspace : IAsyncDisposable
{
    IServiceProvider Services { get; }
    /// <summary>A tool may have changed files: what is loaded in memory has to be checked against the disk before it is used again.</summary>
    void FilesChanged();
}

/// <summary>Creates the workspace an edit sub-agent works in. Implemented by the host, which knows how all layers are composed.</summary>
public interface IEditWorkspaceFactory
{
    IEditWorkspace Create(string rootPath);
}
