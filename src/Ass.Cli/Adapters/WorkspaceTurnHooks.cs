using Ass.Agent.Runtime;
using Ass.Infrastructure.Refactoring;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Cli.Adapters;

/// <summary>Per-turn workspace lifecycle (AR-3a): releases the previous turn's workspace and prefetches the next one (AR-3d).
/// ITurnContext.BeginTurn is already handled by the agent's built-in hook.</summary>
public sealed class WorkspaceTurnHooks(IWorkspaceService workspace, IRefactoringTurnReset? previews = null) : IAgentTurnHooks
{
    public ValueTask BeginTurnAsync(CancellationToken ct)
    {
        previews?.Reset(); // pending refactoring previews belong to the previous turn's workspace
        workspace.BeginTurn();
        workspace.Prefetch(WorkspaceScope.WholeSolution);
        return ValueTask.CompletedTask;
    }

    public ValueTask EndTurnAsync(CancellationToken ct) => ValueTask.CompletedTask;
}
