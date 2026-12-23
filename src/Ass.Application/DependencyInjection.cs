using Ass.Application.Behaviors;
using Ass.Application.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Application;

public static class ApplicationServiceCollectionExtensions
{
    /// <summary>Registers Mediator (source generated), pipeline behaviors and <see cref="ITurnContext"/>.
    /// Ports (IFileSystem, IGitService, ...) must be registered by infrastructure. TurnContext is a singleton:
    /// the agent calls <see cref="ITurnContext.BeginTurn"/> at the start of each turn.</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<ITurnContext, TurnContext>();
        services.AddSingleton<CommandExecutor>();
        services.AddMediator(options =>
        {
            options.ServiceLifetime = ServiceLifetime.Singleton;
            options.PipelineBehaviors =
            [
                typeof(LoggingBehavior<,>),
                typeof(ValidationBehavior<,>),
                typeof(CommandPolicyBehavior<,>),
                typeof(CheckpointBehavior<,>),
            ];
        });
        return services;
    }
}
