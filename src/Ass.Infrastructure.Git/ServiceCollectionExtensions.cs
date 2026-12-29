using Ass.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ass.Infrastructure.Git;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddGitInfrastructure(this IServiceCollection services, string workingDirectory)
        => services.AddGitInfrastructure(o => o.WorkingDirectory = workingDirectory);

    public static IServiceCollection AddGitInfrastructure(this IServiceCollection services, Action<GitOptions> configure)
    {
        var options = new GitOptions();
        configure(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<GitCli>();
        services.TryAddSingleton<GitGate>();
        services.TryAddSingleton<IGitService, GitService>();
        services.TryAddSingleton<ICheckpointService, CheckpointService>();
        services.TryAddSingleton<IWorktreeService, WorktreeService>();
        return services;
    }
}
