using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Agent;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the agent core. The host must provide: ISettingsProvider, ISessionStore, IProjectMemory, ISkillTrustStore, IWorkspaceRoot,
    /// and should provide IApprovalHandler, ISkillTrustPrompt, IAgentTurnHooks (safe defaults: reject / decline / no-op) and AITool singletons.
    /// </summary>
    public static IServiceCollection AddAgent(this IServiceCollection services, string? userSkillsDirectory = null)
    {
        services.TryAddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChatClientProvider, OpenAiChatClientProvider>());
        services.TryAddSingleton<IChatClientFactory, ChatClientFactory>();
        services.TryAddSingleton<IConversationSummarizer, ModelConversationSummarizer>();
        services.TryAddSingleton<ISkillSetHasher, Sha256SkillSetHasher>();
        services.TryAddSingleton<ISkillTrustPrompt, DecliningSkillTrustPrompt>();
        services.TryAddSingleton<IApprovalHandler, RejectingApprovalHandler>();
        services.TryAddSingleton<IAgentTurnHooks, NoOpAgentTurnHooks>();
        services.TryAddSingleton(new AgentPaths(userSkillsDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ass", "skills")));
        services.TryAddSingleton(new AgentFeatureOptions());
        services.TryAddSingleton<SkillsSourceProvider>();
        services.TryAddSingleton<SkillCatalog>();
        services.TryAddSingleton<ISkillCatalog>(sp => sp.GetRequiredService<SkillCatalog>());
        services.TryAddSingleton<Tools.IToolFeatureDetector, Tools.WorkspaceToolFeatureDetector>();
        services.TryAddSingleton<IHarnessAgentFactory, HarnessAgentFactory>();
        services.TryAddSingleton<IAgentRunnerFactory, AgentRunnerFactory>();
        return services;
    }
}

internal sealed class DecliningSkillTrustPrompt : ISkillTrustPrompt
{
    public ValueTask<bool> ConfirmAsync(SkillTrustRequest request, CancellationToken ct) => new(false);
}

internal sealed class RejectingApprovalHandler : IApprovalHandler
{
    public ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct) => new(ApprovalDecision.Reject);
}

internal sealed class NoOpAgentTurnHooks : IAgentTurnHooks
{
    public ValueTask BeginTurnAsync(CancellationToken ct) => ValueTask.CompletedTask;
    public ValueTask EndTurnAsync(CancellationToken ct) => ValueTask.CompletedTask;
}
