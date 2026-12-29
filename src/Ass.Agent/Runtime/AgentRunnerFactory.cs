using Ass.Agent.Providers;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

/// <param name="SubAgentUsage">
/// The accumulator the runner takes sub-agent usage from. The host attaches its session totals to it (late usage) and discards it when
/// the session is replaced; null when the runtime has no sub-agent.
/// </param>
public sealed record AgentRuntime(IAgentRunner Runner, Skills.ProjectSkillsStatus SkillsStatus, Tools.SubAgentUsage? SubAgentUsage = null);

/// <summary>Composition entry point for the UI: loads settings, builds client, harness agent and runner.</summary>
public interface IAgentRunnerFactory
{
    Task<Result<AgentRuntime>> CreateAsync(CancellationToken ct);
}

internal sealed class AgentRunnerFactory(
    ISettingsProvider settings,
    IChatClientFactory clients,
    IHarnessAgentFactory harness,
    IEnumerable<AITool> tools,
    ISessionStore store,
    IApprovalHandler approvals,
    IAgentTurnHooks hooks,
    IApprovalPreviewProvider? previews = null,
    Tools.IApprovalAutoResolver? autoResolver = null,
    Tools.IPlanModeGuard? planGuard = null,
    ILessonStore? lessons = null,
    Tools.SubAgentHost? subAgents = null,
    Tools.IToolFeatureDetector? toolFeatures = null) : IAgentRunnerFactory
{
    public async Task<Result<AgentRuntime>> CreateAsync(CancellationToken ct)
    {
        var s = await settings.LoadAsync(ct).ConfigureAwait(false);
        var client = clients.Create(s);
        if (client.IsFailure) return Result<AgentRuntime>.Fail(client.Error!);
        // Tool groups that cannot work here (knowledge base without a path, OpenSpec without openspec/) are left out:
        // their definitions would be sent with every request. Without a detector every registered tool is used.
        var selected = toolFeatures is null ? tools.ToList() : toolFeatures.Detect(s).Select(tools);
        if (subAgents is not null)
        {
            subAgents.Client = client.Value; // sub-agents run on the same model
            subAgents.Tools = selected;      // and choose from the same tool set
            subAgents.Guard = s.HistoryPruning ? new ContextGuardOptions(s.MaxContextWindowTokens, s.MaxOutputTokens) : null;
            subAgents.MaxOutputTokens = s.MaxOutputTokens;
        }
        // The main conversation only: a sub-agent has its own short one and its own limits.
        var guard = s.HistoryPruning ? new ContextGuard(client.Value, new ContextGuardOptions(s.MaxContextWindowTokens, s.MaxOutputTokens)) : null;
        var bundle = await harness.CreateAsync(guard ?? client.Value, s, selected, ct).ConfigureAwait(false);
        var runner = new AgentRunner(bundle.Agent, s.EffectiveProvider, s.Model!, bundle.ConfigHash, store, approvals, hooks, previews, autoResolver: autoResolver, planGuard: planGuard, lessons: lessons,
            pruning: s.HistoryPruning ? HistoryPruningOptions.Default : HistoryPruningOptions.Disabled, subAgentUsage: subAgents?.Usage, subAgentProgress: subAgents?.Progress, contextGuard: guard);
        return Result<AgentRuntime>.Ok(new AgentRuntime(runner, bundle.SkillsStatus, subAgents?.Usage));
    }
}
