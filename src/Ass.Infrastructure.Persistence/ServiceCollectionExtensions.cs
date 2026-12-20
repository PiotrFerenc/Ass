using Ass.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ass.Infrastructure.Persistence;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers settings, session store, project memory and skill trust store. Requires IWorkspaceRoot and logging.</summary>
    public static IServiceCollection AddPersistenceInfrastructure(this IServiceCollection services, Action<PersistenceOptions>? configure = null)
    {
        var options = new PersistenceOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<SettingsProvider>();
        services.TryAddSingleton<ISettingsProvider>(sp => sp.GetRequiredService<SettingsProvider>());
        services.TryAddSingleton<SessionStore>();
        services.TryAddSingleton<ISessionStore>(sp => sp.GetRequiredService<SessionStore>());
        services.TryAddSingleton<ISessionSummaryStore>(sp => sp.GetRequiredService<SessionStore>());
        services.TryAddSingleton<ProjectMemory>();
        services.TryAddSingleton<IProjectMemory>(sp => sp.GetRequiredService<ProjectMemory>());
        services.TryAddSingleton<IProjectMemoryStore>(sp => sp.GetRequiredService<ProjectMemory>());
        services.TryAddSingleton<ISkillTrustStore, SkillTrustStore>();
        return services;
    }
}
