using Ass.Application.Abstractions;
using Ass.Infrastructure.Roslyn.Diagnostics;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Search;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn;

public static class RoslynServiceCollectionExtensions
{
    /// <summary>
    /// Registers workspace service, code navigation and diagnostics. Requires <see cref="IWorkspaceRoot"/> to be registered, and <see cref="IWorkspaceFiles"/> for code search.
    /// The workspace service is a singleton (so Prefetch can run at startup); it keeps the loaded solution across turns and revalidates it on BeginTurn (AR-3a).
    /// <paramref name="configure"/> tunes it (idle unload, see <see cref="RoslynWorkspaceOptions"/>).
    /// </summary>
    public static IServiceCollection AddRoslynInfrastructure(this IServiceCollection services, Action<RoslynWorkspaceOptions>? configure = null)
    {
        var options = new RoslynWorkspaceOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.TryAddSingleton<IWorkspaceService, RoslynWorkspaceService>();
        services.TryAddSingleton<ICodeNavigation, RoslynCodeNavigation>();
        services.TryAddSingleton<IRepoMapSource, RoslynRepoMap>();
        services.TryAddSingleton<ICodeSearch, RoslynCodeSearch>();
        services.TryAddSingleton<IDiagnosticsService, RoslynDiagnosticsService>();
        return services;
    }
}
