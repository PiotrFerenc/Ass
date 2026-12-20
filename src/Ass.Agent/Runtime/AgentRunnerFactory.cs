using Ass.Agent.Providers;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

public sealed record AgentRuntime(IAgentRunner Runner, Skills.ProjectSkillsStatus SkillsStatus);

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
    Tools.ExploreClientHolder? exploreClient = null) : IAgentRunnerFactory
{
    public async Task<Result<AgentRuntime>> CreateAsync(CancellationToken ct)
    {
        var s = await settings.LoadAsync(ct).ConfigureAwait(false);
        var client = clients.Create(s);
        if (client.IsFailure) return Result<AgentRuntime>.Fail(client.Error!);
        if (exploreClient is not null) exploreClient.Client = client.Value; // explore sub-agent runs on the same model
        var bundle = await harness.CreateAsync(client.Value, s, tools, ct).ConfigureAwait(false);
        var runner = new AgentRunner(bundle.Agent, s.EffectiveProvider, s.Model!, bundle.ConfigHash, store, approvals, hooks, previews, autoResolver: autoResolver, planGuard: planGuard, lessons: lessons);
        return Result<AgentRuntime>.Ok(new AgentRuntime(runner, bundle.SkillsStatus));
    }
}
