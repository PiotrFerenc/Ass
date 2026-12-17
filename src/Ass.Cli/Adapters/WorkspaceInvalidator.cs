using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Cli.Adapters;

/// <summary>Invalidates the Roslyn workspace after tool calls that can change files behind its back (AR-3f).</summary>
public sealed class WorkspaceInvalidator
{
    private readonly IWorkspaceService workspace;
    private readonly IWorkspaceRoot? root;

    public WorkspaceInvalidator(IWorkspaceService workspace) => this.workspace = workspace;

    public WorkspaceInvalidator(IWorkspaceService workspace, IWorkspaceRoot root) : this(workspace) => this.root = root;

    private readonly Dictionary<string, IReadOnlyDictionary<string, object?>?> _args = new();

    public void OnToolStarted(string callId, IReadOnlyDictionary<string, object?>? arguments) => _args[callId] = arguments;

    /// <summary>Returns true when the workspace was invalidated.</summary>
    public bool OnToolCompleted(string callId, string toolName)
    {
        _args.Remove(callId, out var args);
        // write_file / edit_file change one file: push its new text into the loaded workspace instead of reloading
        // the whole solution, so diagnostics and later refactoring previews see the edit (and stay fast on big solutions).
        if (toolName is ToolNames.WriteFile or ToolNames.EditFile) NotifyFileChanged(args);

        var mutates = toolName switch
        {
            ToolNames.RunShell => ShellMutationClassifier.MayMutateSources(ToolArguments.GetString(args, "command")),
            ToolNames.GitCreateBranch => true, // switches the working tree
            // project files, packages, formatting and generated migrations change what the solution compiles
            ToolNames.NuGetAdd or ToolNames.ApplyProjectEdit or ToolNames.ApplyFormatCode
                or ToolNames.EfAddMigration or ToolNames.EfRemoveMigration => true,
            _ => false,
        };
        if (mutates) workspace.Invalidate();
        return mutates;
    }

    private void NotifyFileChanged(IReadOnlyDictionary<string, object?>? args)
    {
        var path = ToolArguments.GetString(args, "path");
        if (root is null || string.IsNullOrWhiteSpace(path)) { workspace.Invalidate(); return; }
        try
        {
            var resolved = root.Resolve(path);
            if (resolved.IsFailure || !File.Exists(resolved.Value)) return; // the tool failed: nothing changed on disk
            workspace.NotifyFileWritten(resolved.Value, File.ReadAllText(resolved.Value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            workspace.Invalidate();
        }
    }
}
