using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Cli.Adapters;

/// <summary>
/// Tells the Roslyn workspace about tool calls that can change files behind its back (AR-3f) and starts refreshing it in
/// the background right away, so the refresh runs while the model is thinking instead of blocking the next Roslyn tool.
/// </summary>
public sealed class WorkspaceInvalidator : IDisposable
{
    /// <summary>More calls than this without a completion can only be leftovers of abandoned turns.</summary>
    private const int MaxPendingCalls = 256;

    private readonly IWorkspaceService workspace;
    private readonly IWorkspaceRoot? root;
    private readonly object _lock = new();
    // Only the arguments this class needs; never the whole argument set (write_file carries the full file content).
    private readonly Dictionary<string, (string? Path, string? Command, IReadOnlyList<string>? Edited)> _pending = new();
    private Timer? _prefetchTimer;

    public WorkspaceInvalidator(IWorkspaceService workspace) => this.workspace = workspace;

    public WorkspaceInvalidator(IWorkspaceService workspace, IWorkspaceRoot root) : this(workspace) => this.root = root;

    /// <summary>
    /// How long to wait after an invalidating call before refreshing in the background; a further invalidating call
    /// restarts the wait, so a burst of shell commands causes one refresh. Zero refreshes immediately.
    /// </summary>
    public TimeSpan PrefetchDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Number of started calls whose completion has not been seen yet.</summary>
    internal int PendingCalls { get { lock (_lock) { return _pending.Count; } } }

    public void OnToolStarted(string callId, IReadOnlyDictionary<string, object?>? arguments)
    {
        var entry = (ToolArguments.GetString(arguments, "path"), ToolArguments.GetString(arguments, "command"), EditBatch.Paths(arguments));
        lock (_lock)
        {
            if (_pending.Count >= MaxPendingCalls) { _pending.Clear(); }
            _pending[callId] = entry;
        }
    }

    /// <summary>
    /// Forgets calls that never completed (cancelled or failed turns), so their arguments do not stay in memory for
    /// the rest of the process. Called at the start of every turn.
    /// </summary>
    public void Reset()
    {
        lock (_lock) { _pending.Clear(); }
    }

    /// <summary>Returns true when source or project files may have changed (the caller tells the user).</summary>
    public bool OnToolCompleted(string callId, string toolName)
    {
        (string? Path, string? Command, IReadOnlyList<string>? Edited) args;
        lock (_lock) { _pending.Remove(callId, out args); }
        // write_file / edit_file(s) change known files: push their new text into the loaded workspace instead of reloading
        // the whole solution, so diagnostics and later refactoring previews see the edit (and stay fast on big solutions).
        if (toolName is ToolNames.WriteFile or ToolNames.EditFile) NotifyFileChanged(args.Path);
        if (toolName == ToolNames.EditFiles)
        {
            if (args.Edited is not { Count: > 0 } edited) InvalidateAndRefresh();
            else foreach (var path in edited) NotifyFileChanged(path);
        }

        var effect = toolName switch
        {
            ToolNames.RunShell or ToolNames.ShellStart => ShellMutationClassifier.Classify(args.Command),
            ToolNames.GitCreateBranch => ShellEffect.Sources, // switches the working tree
            ToolNames.CopyPath or ToolNames.MovePath or ToolNames.DeletePath
                or ToolNames.CopyPaths or ToolNames.MovePaths or ToolNames.DeletePaths => ShellEffect.Sources, // files appear and disappear
            // project files, packages and formatting change what the solution compiles
            ToolNames.NuGetAdd or ToolNames.ApplyProjectEdit or ToolNames.ApplyFormatCode or ToolNames.ApplyDelegatedEdits => ShellEffect.Sources,
            // these run dotnet build/test themselves, with the same implicit restore as the shell commands
            ToolNames.BuildProject or ToolNames.RunTests or ToolNames.RunAffectedTests or ToolNames.ListTests => ShellEffect.BuildOutputs,
            _ => ShellEffect.None,
        };
        if (effect == ShellEffect.None) return false;
        workspace.Invalidate();
        SchedulePrefetch();
        return effect == ShellEffect.Sources;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _prefetchTimer?.Dispose();
            _prefetchTimer = null;
        }
    }

    private void SchedulePrefetch()
    {
        if (PrefetchDelay <= TimeSpan.Zero)
        {
            workspace.Prefetch(WorkspaceScope.WholeSolution);
            return;
        }
        lock (_lock)
        {
            _prefetchTimer ??= new Timer(_ => workspace.Prefetch(WorkspaceScope.WholeSolution));
            _prefetchTimer.Change(PrefetchDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void NotifyFileChanged(string? path)
    {
        if (root is null || string.IsNullOrWhiteSpace(path)) { InvalidateAndRefresh(); return; }
        try
        {
            var resolved = root.Resolve(path);
            if (resolved.IsFailure || !File.Exists(resolved.Value)) return; // the tool failed: nothing changed on disk
            // A build input (.csproj, Directory.Build.props...) makes the workspace service schedule its own refresh.
            workspace.NotifyFileWritten(resolved.Value, File.ReadAllText(resolved.Value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InvalidateAndRefresh();
        }
    }

    /// <summary>The new text could not be handed over: let the workspace find out from the disk, in the background.</summary>
    private void InvalidateAndRefresh()
    {
        workspace.Invalidate();
        SchedulePrefetch();
    }
}
