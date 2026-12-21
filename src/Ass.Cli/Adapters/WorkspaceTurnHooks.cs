using Ass.Agent.Runtime;
using Ass.Infrastructure.Refactoring;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Cli.Adapters;

/// <summary>Workspace lifecycle at a turn boundary (AR-3g): the loaded workspace is kept, but the user may have edited
/// files since the last turn, so it is checked against the disk, in the background, before the first tool needs it (AR-3d).
/// ITurnContext.BeginTurn is already handled by the agent's built-in hook.</summary>
public sealed class WorkspaceTurnHooks(IWorkspaceService workspace, IRefactoringTurnReset? previews = null, WorkspaceInvalidator? invalidator = null) : IAgentTurnHooks
{
    public ValueTask BeginTurnAsync(CancellationToken ct)
    {
        previews?.Reset(); // drops expired previews only: a preview stays applicable in later turns until its files change
        invalidator?.Reset(); // tool calls of a cancelled turn never complete
        workspace.BeginTurn();
        workspace.Prefetch(WorkspaceScope.WholeSolution);
        return ValueTask.CompletedTask;
    }

    public ValueTask EndTurnAsync(CancellationToken ct) => ValueTask.CompletedTask;
}
