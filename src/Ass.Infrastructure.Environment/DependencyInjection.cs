using Ass.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ass.Infrastructure.Environment;

public static class EnvironmentInfrastructureExtensions
{
    /// <summary>Registers workspace root, file system, command policy and shell runner. ICommandPolicy needs ISettingsProvider.</summary>
    public static IServiceCollection AddEnvironmentInfrastructure(this IServiceCollection services, Action<WorkspaceOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        services.AddOptions<WorkspaceOptions>().Configure(configure);
        services.TryAddSingleton<WorkspaceRoot>();
        services.TryAddSingleton<IWorkspaceRoot>(sp => sp.GetRequiredService<WorkspaceRoot>());
        services.TryAddSingleton<IFileSystem, FileSystemService>();
        services.TryAddSingleton<IWorkspaceFiles, WorkspaceFiles>();
        services.TryAddSingleton<IPathOperations, PathOperationsService>();
        services.TryAddSingleton<IShellRunner, ShellRunner>();
        services.TryAddSingleton<IBackgroundShell, BackgroundShell>();   // disposed with the container, which stops the processes
        services.TryAddSingleton<IKnowledgeBase>(sp =>
        {
            // Read-only, optional. Settings are loaded once; changing Ass:KnowledgeBasePath needs a restart (like the command policy).
            var settings = sp.GetRequiredService<ISettingsProvider>().LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            return new KnowledgeBaseService(settings.KnowledgeBasePath);
        });
        services.TryAddSingleton<IOpenSpec>(sp => new OpenSpecService(sp.GetRequiredService<WorkspaceRoot>()));
        services.TryAddSingleton<IProjectService, ProjectService>();
        services.TryAddSingleton<ICommandPolicy>(sp =>
        {
            // Settings are loaded once; the policy is rebuilt only on process restart.
            var settings = sp.GetRequiredService<ISettingsProvider>().LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            return new CommandPolicy(settings);
        });
        return services;
    }
}
