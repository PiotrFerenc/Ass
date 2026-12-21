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
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<LessonStore>(sp => ActivatorUtilities.CreateInstance<LessonStore>(sp));
        services.TryAddSingleton<SharedLessonSource>(sp =>
        {
            // Read once at start (like the knowledge base): changing Ass:SharedLessonsPath needs a restart.
            var settings = sp.GetRequiredService<ISettingsProvider>().LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            return new SharedLessonSource(settings.SharedLessonsPath);
        });
        services.TryAddSingleton<CompositeLessonStore>();
        services.TryAddSingleton<ILessonStore>(sp => sp.GetRequiredService<CompositeLessonStore>());
        services.TryAddSingleton<ISharedLessons>(sp => sp.GetRequiredService<CompositeLessonStore>());
        services.TryAddSingleton<ISkillTrustStore, SkillTrustStore>();
        services.TryAddSingleton<ICoverageStore, CoverageStore>();
        return services;
    }
}
