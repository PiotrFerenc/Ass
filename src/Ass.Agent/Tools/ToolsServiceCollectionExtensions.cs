using Ass.Agent.Runtime;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ass.Agent.Tools;

public static class AgentToolsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the agent-facing tools as singleton <see cref="AITool"/>s, the approval preview provider, per-call shell approval resolution and
    /// the built-in turn hook (ITurnContext.BeginTurn). Requires AddApplication() and the Application ports. Safe to call once; AddAgent may be
    /// called before or after.
    /// </summary>
    public static IServiceCollection AddAgentTools(this IServiceCollection services)
    {
        services.TryAddSingleton<PreviewCache>();
        services.TryAddSingleton<Ass.Application.Features.Build.FormatPreviewStore>();
        services.TryAddSingleton<IApprovalPreviewProvider, ToolApprovalPreviewProvider>();
        services.TryAddSingleton<IApprovalAutoResolver, ShellApprovalAutoResolver>();
        services.TryAddSingleton<IPlanModeGuard>(sp => new PlanModeGuard(sp.GetRequiredService<Ass.Application.Abstractions.IWorkspaceRoot>()));
        services.TryAddSingleton<ExploreClientHolder>();
        services.TryAddSingleton(sp => new ExploreSubAgent(sp, sp.GetRequiredService<ExploreClientHolder>(), Prompt.SystemPromptBuilder.ExploreMode));
        services.TryAddSingleton<ToolCatalog>();
        foreach (var name in ToolNames.All)
        {
            var n = name;
            services.AddSingleton<AITool>(sp => sp.GetRequiredService<ToolCatalog>().Get(n));
        }
        services.AddAgentTurnHookCore(sp => ActivatorUtilities.CreateInstance<BuiltInTurnHook>(sp), builtIn: true);
        return services;
    }

    /// <summary>Adds a turn hook (composed with the built-in ones). Hooks run in registration order at turn start, reverse at turn end.</summary>
    public static IServiceCollection AddAgentTurnHook<T>(this IServiceCollection services) where T : class, IAgentTurnHooks
    {
        services.TryAddSingleton<T>();
        return services.AddAgentTurnHookCore(sp => sp.GetRequiredService<T>(), builtIn: false);
    }

    private static IServiceCollection AddAgentTurnHookCore(this IServiceCollection services, Func<IServiceProvider, IAgentTurnHooks> factory, bool builtIn)
    {
        services.AddSingleton(new TurnHookRegistration(factory, builtIn));
        services.Replace(ServiceDescriptor.Singleton<IAgentTurnHooks, CompositeAgentTurnHooks>());
        return services;
    }
}
