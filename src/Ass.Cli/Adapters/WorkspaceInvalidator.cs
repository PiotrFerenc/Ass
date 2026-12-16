using Ass.Agent.Tools;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Cli.Adapters;

/// <summary>Invalidates the Roslyn workspace after tool calls that can change files behind its back (AR-3f).</summary>
public sealed class WorkspaceInvalidator(IWorkspaceService workspace)
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, object?>?> _args = new();

    public void OnToolStarted(string callId, IReadOnlyDictionary<string, object?>? arguments) => _args[callId] = arguments;

    /// <summary>Returns true when the workspace was invalidated.</summary>
    public bool OnToolCompleted(string callId, string toolName)
    {
        _args.Remove(callId, out var args);
        var mutates = toolName switch
        {
            ToolNames.RunShell => ShellMutationClassifier.MayMutateSources(ToolArguments.GetString(args, "command")),
            ToolNames.GitCreateBranch => true, // switches the working tree
            _ => false,
        };
        if (mutates) workspace.Invalidate();
        return mutates;
    }
}
