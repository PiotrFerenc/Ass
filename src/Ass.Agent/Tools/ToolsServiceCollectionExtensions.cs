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
        services.TryAddSingleton<SubAgentHost>();
        services.TryAddSingleton(sp => new SubAgent(sp, sp.GetRequiredService<SubAgentHost>()));
        services.TryAddSingleton(sp => new EditAgents(sp.GetRequiredService<SubAgent>(), sp.GetRequiredService<SubAgentHost>(),
            sp.GetRequiredService<Ass.Application.Abstractions.IWorktreeService>(), sp.GetRequiredService<Ass.Application.Abstractions.IProjectMemory>(), sp.GetService<IEditWorkspaceFactory>()));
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
